# -*- coding: utf-8 -*-
"""LLM 파이프라인 실행 진입점 (로컬 실행용)

폴더 구조 가정:
    AI리빙랩/
    ├── 10_templates/          three_rooms_*.json
    ├── 11_mock_oracle/        mock_v3.py, oracle.py
    ├── 12_task_generator/     oracle_verified_tasks/L1~L3/*.json
    └── 13_llm_pipeline/       main.py, llm_client.py, options.py, .env, LLM_logs/

실행 예:
    python main.py --levels 1 2 3 --limit 1 --dummy     # 레벨별 1개, API 없이 연결 테스트
    python main.py --levels 1 2 3 --limit 1             # 레벨별 1개, 실제 LLM
    python main.py --levels 1 2 3                       # 전체 60개
    python main.py --limit 1 --judge                    # LLM 판정관 포함
    python main.py --limit 1 --prompt no_physics        # 물리 규칙 설명 뺀 프롬프트
    python main.py --levels 1 --runs 3                  # 같은 과제를 선택지 순서만 바꿔 3번
    python main.py --limit 1 --retries 2                # 2번 연속 실패해야 오라클 개입 (10/14 파일럿 방식)

오라클 개입 (actor=oracle로 기록, step 수에는 안 셈)
    - 실패: 에이전트 행동이 실패하면 바로 (--retries 1)
    - 반복: 성공은 했지만 최근 --repeat-window step 안의 상태로 되돌아가는 일이
            --repeat-limit 번 연속되면 (빙빙 도는 경우)
    - stuck: 같은 상태에서 같은 행동이 --stuck-limit 번 실패하거나, 반복 개입을 --stuck-limit 번
      하고도 또 반복되면 → 오라클이 최대 --takeover-steps step 연속 진행 (trigger=takeover)
      (첫 step 이후로는 이동(MoveTo)만 대신함. 열쇠 줍기·Unlock·Put 같은 판단은 에이전트에게 남김)
      → 이걸 --max-takeovers 번 하고도 또 막히면 stuck으로 기록하고 에피소드 종료
      (기본 --max-takeovers 0: takeover 없이 막히면 바로 stuck 종료)
    - 그때 목표를 이미 달성한 상태였다면 결과를 stuck 대신 no_done으로 기록 (Done을 안 고르고 맴돈 경우)
      (오라클이 되돌려도 LLM이 같은 실수로 돌아오는 경우, API 낭비 방지)
    - 오라클 정답이 환경에서 실패하면 env_mismatch로 기록하고 에피소드 종료
    python main.py --env unity --limit 1 --dummy        # Unity(또는 mock_server.py)에 TCP로 연결
"""

import argparse
import glob
import json
import random
import re
import sys
import time
from collections import deque
from pathlib import Path

# ── 경로 설정 (실행 위치와 상관없이 동작) ──────────────────────────
PIPELINE_DIR = Path(__file__).resolve().parent
ROOT = PIPELINE_DIR.parent
TEMPLATE_DIR = ROOT / "10_templates"
MOCK_DIR = ROOT / "11_mock_oracle"
TASK_DIR = ROOT / "12_task_generator" / "oracle_verified_tasks"
HAND_TASK_DIR = ROOT / "12_task_generator" / "손과제 json 파일"
LOG_DIR = PIPELINE_DIR / "LLM_logs"

sys.path.insert(0, str(MOCK_DIR))
from mock_v3 import MockUnityEnvironment  # noqa: E402
from oracle import oracle  # noqa: E402

from llm_client import DEFAULT_MODEL, DummyAgent, LLMAgent, LLMEvaluator  # noqa: E402
from options import generate_action_candidates  # noqa: E402


def load_templates():
    templates = {}
    for path in glob.glob(str(TEMPLATE_DIR / "*.json")):
        with open(path, "r", encoding="utf-8") as f:
            templates[Path(path).stem] = json.load(f)
    if not templates:
        raise FileNotFoundError(f"템플릿을 찾지 못했습니다: {TEMPLATE_DIR}")
    return templates


# ── 행동 문자열 -> 통신용 메시지 ─────────────────────────────────
def action_to_step_msg(action_str):
    if action_str == "Done()":
        return {"type": "step", "action": "Done"}

    match = re.match(r"([A-Za-z]+)\((.*)\)", action_str)
    if not match:
        return {"type": "step", "action": "invalid_action"}

    action_type = match.group(1)
    args = [a.strip() for a in match.group(2).split(",")]
    msg = {"type": "step", "action": action_type}

    if action_type in ("MoveTo", "PickUp", "Open"):
        msg["target"] = args[0]
    elif action_type == "Unlock":
        msg["target"], msg["tool"] = args[0], args[1]
    elif action_type == "Put":
        msg["target"], msg["place"] = args[0], args[1]
    return msg


# ── 에피소드 1개 실행 ──────────────────────────────────────────
def run_episode(task_data, answer, templates, agent, episode_id, model_name, temperature, judge=None,
                retries_before_oracle=1, env=None, prompt_condition="full", run=0,
                repeat_window=6, repeat_limit=2, stuck_limit=3, takeover_steps=3, max_takeovers=0,
                intro_delay=0.0):
    # env를 안 넘기면 에피소드마다 새 Mock 사용 (Unity는 연결 하나를 계속 재사용)
    env = env or MockUnityEnvironment(templates=templates)
    # 선택지 셔플 재현용. run 0은 기존과 같은 순서, run 1부터는 순서만 다르게
    seed = task_data.get("seed")
    rng = random.Random(seed if run == 0 else f"{seed}-run{run}")

    reset_result = env.reset(task_data)
    if intro_delay:  # 데모 녹화용: 시작 화면(지시문·배치)을 잠깐 보여 준 뒤 첫 행동
        time.sleep(intro_delay)
    observation = reset_result["observation"]
    full_state = reset_result["full_state"]
    max_steps = getattr(env, "max_steps", None) or task_data.get("max_steps", 20)

    done = False
    step_num = 0
    step_result = None
    history_log, step_logs = [], []
    total_tokens = num_failures = num_oracle_steps = 0
    judge_tokens = 0  # 판정관이 쓴 토큰 (에이전트 tokens와 별도)
    consecutive_failures = 0  # 연속 실패 횟수 (성공하거나 오라클이 개입하면 0으로)
    num_repeat_interventions = 0
    recent_states = deque(maxlen=repeat_window)  # 최근 상태 (반복 감지용)
    recent_states.append(_state_key(observation))
    repeat_count = 0
    same_fail = {}  # (상태, 행동) → 실패 횟수 (stuck 감지용)
    stuck_reason = None
    repeat_streak = 0      # 마지막 takeover 이후 반복 개입 횟수
    num_takeovers = 0
    episode_result = "in_progress"

    print(f"\n--- 에피소드 시작: {episode_id} (L{task_data.get('level')}, seed {seed}, run {run}, "
          f"{prompt_condition}) ---")

    while not done and step_num < max_steps:
        step_num += 1

        candidates = generate_action_candidates(observation, rng=rng)

        plan = oracle(full_state, full_state.get("goal"), templates=templates)
        if not plan.get("solvable", False):
            episode_result = "unsolvable"
            print("  🚨 오라클 판정: unsolvable")
            break
        oracle_action = plan.get("next_action")

        # 엔진 판정: 모든 선택지를 현재 상태 기준으로 판정 (상태는 안 바뀜)
        t0 = time.perf_counter()
        v = env.validate([action_to_step_msg(c) for c in candidates])["results"]
        validate_ms = round((time.perf_counter() - t0) * 1000, 1)  # 엔진 판정 시간 (H3 비교용)
        validate_result = [{"action": c, "success": r["success"], "fail_reason": r["fail_reason"]}
                           for c, r in zip(candidates, v)]
        # 오라클 정답이 선택지에 있으면 엔진도 성공으로 보는지 (None = 선택지에 없음)
        oracle_valid = next((r["success"] for r in validate_result if r["action"] == oracle_action), None)

        # LLM 판정 (--judge 옵션일 때만): 엔진 판정과 비교용
        llm_judge = None
        if judge:
            jr = judge.evaluate_candidates(observation, candidates)
            llm_judge = jr.get("results", [])
            judge_tokens += jr.get("tokens", 0)

        t0 = time.perf_counter()
        result = agent.get_action(observation, history_log, candidates)
        agent_ms = round((time.perf_counter() - t0) * 1000, 1)  # 탐색 LLM 응답 시간
        if result["action"] is None:
            episode_result = "api_error"
            break
        total_tokens += result.get("tokens", 0)
        action = result["action"]

        prev_state_key = _state_key(observation)  # 행동 전 상태 (stuck 감지용)
        step_result = env.step(action_to_step_msg(action))
        done = step_result["done"]
        observation = step_result["observation"]
        full_state = step_result["full_state"]

        history_log.append({"step": step_num, "actor": "agent","action": action,
                            "success": step_result["success"], "fail_reason": step_result["fail_reason"]})
        step_logs.append({
            "episode_id": episode_id, "step": step_num, "actor": "agent",
            "action": action, "choice": result["choice_idx"],
            "num_options": len(candidates), "options": candidates,
            "oracle_action": oracle_action, "oracle_valid": oracle_valid,
            "validate": validate_result, "llm_judge": llm_judge,
            "validate_ms": validate_ms, "num_validated": len(candidates), "agent_ms": agent_ms,
            "success": step_result["success"], "fail_reason": step_result["fail_reason"],
            "raw_response": result["raw_response"], "mismatch": result.get("mismatch", False),
            "retries": result.get("retries", 0), "prompt": result.get("prompt", ""),
            "consecutive_failures": consecutive_failures + (0 if step_result["success"] else 1),
        })
        print(f"  Step {step_num} | 선택지 {len(candidates)} | {action} | "
              f"{'Success' if step_result['success'] else 'Fail (' + str(step_result['fail_reason']) + ')'}")

        # 오라클 개입 여부 결정
        #   failure: 연속 실패가 retries_before_oracle번에 도달 (기본 1 = 실패 즉시, 연구 계획 슬라이드와 동일)
        #   repeat : 성공했지만 최근 상태로 되돌아가는 일이 repeat_limit번 연속 (빙빙 도는 경우)
        trigger = None
        if step_result["success"]:
            consecutive_failures = 0
            key = _state_key(observation)
            repeat_count = repeat_count + 1 if key in recent_states else 0
            recent_states.append(key)
            if repeat_limit and repeat_count >= repeat_limit and not done:
                trigger = "repeat"
        else:
            num_failures += 1
            consecutive_failures += 1
            fk = (prev_state_key, action)
            same_fail[fk] = same_fail.get(fk, 0) + 1
            if stuck_limit and same_fail[fk] >= stuck_limit:
                stuck_reason = f"같은 상태에서 {action} 실패 {same_fail[fk]}번"
                same_fail[fk] = 0
            if consecutive_failures >= max(1, retries_before_oracle) and not done:
                trigger = "failure"

        # 반복 개입을 stuck_limit번 했는데도 계속 빙빙 도는 경우
        if trigger == "repeat" and stuck_limit and repeat_streak >= stuck_limit:
            stuck_reason = f"반복 개입 {repeat_streak}번 후에도 반복"

        # stuck: 끝내지 않고 오라클이 몇 step 연속으로 진행시켜 막힌 구간을 넘겨줌
        # (그래야 열쇠·문처럼 뒤쪽 단계의 상태도 탐색됨). takeover를 다 쓰면 그때 종료
        if stuck_reason:
            if num_takeovers >= max_takeovers:
                # 목표는 이미 달성했는데 Done()을 안 골라서 맴돈 경우는 따로 구분 (no_done)
                goal_met = oracle(full_state, full_state.get("goal"), templates=templates).get("next_action") == "Done()"
                episode_result = "no_done" if goal_met else "stuck"
                extra = f" (오라클 이동 대행 {num_takeovers}번 다 씀)" if max_takeovers else ""
                print(f"  🔁 {episode_result}: {stuck_reason}{extra} → 에피소드 종료")
                break
            print(f"  🔁 stuck: {stuck_reason} → 오라클이 이동을 최대 {takeover_steps} step 대신 진행")
            trigger = "takeover"
            stuck_reason = None

        if trigger:
            n_oracle = takeover_steps if trigger == "takeover" else 1
            for k in range(n_oracle):
                if trigger == "failure" and k == 0:
                    o_action = oracle_action  # 실패는 상태가 안 바뀌므로 그대로
                else:
                    # 상태가 바뀌었으니 오라클 정답을 다시 계산
                    plan = oracle(full_state, full_state.get("goal"), templates=templates)
                    if not plan.get("solvable", False):
                        episode_result = "unsolvable"
                        print("  🚨 오라클 판정: unsolvable")
                        break
                    o_action = plan.get("next_action")
                if not o_action or o_action == "Done()":
                    break  # 목표 직전까지 왔으면 Done은 에이전트가 고르게 둠
                if trigger == "takeover" and k > 0 and not o_action.startswith("MoveTo"):
                    break  # takeover는 이동만 대신함: 열쇠 줍기·Unlock·Put 같은 판단은 에이전트에게 남김
                consecutive_failures = repeat_count = 0
                o_result = env.step(action_to_step_msg(o_action), count_step=False)
                num_oracle_steps += 1
                observation = o_result["observation"]
                full_state = o_result["full_state"]
                done = o_result["done"]
                # 기록은 지우지 않음: 오라클이 되돌린 뒤 LLM이 같은 곳으로 돌아오는 순환도 잡기 위해
                recent_states.append(_state_key(observation))

                step_logs.append({
                    "episode_id": episode_id, "step": step_num, "actor": "oracle", "trigger": trigger,
                    "action": o_action,
                    "success": o_result["success"], "fail_reason": o_result["fail_reason"],
                })
                history_log.append({
                    "step": step_num, "actor": "oracle", "action": o_action,
                    "success": o_result["success"], "fail_reason": o_result["fail_reason"]})
                print(f"    -> [Oracle 개입: {trigger}] {o_action} | "
                      f"{'Success' if o_result['success'] else 'Fail (' + str(o_result['fail_reason']) + ')'}")

                # 오라클(규칙) 정답을 환경(엔진)이 실패로 판정 → 규칙과 엔진이 어긋남
                # 이후 상태는 믿을 수 없으니 에피소드 종료 (이 step까지의 로그는 남음)
                if not o_result["success"]:
                    episode_result = "env_mismatch"
                    print("  ⚠️ env_mismatch: 오라클 정답이 환경에서 실패 → 에피소드 종료")
                    break
                if done:
                    break
            if episode_result in ("unsolvable", "env_mismatch"):
                break
            if trigger == "repeat":
                num_repeat_interventions += 1
                repeat_streak += 1
            elif trigger == "takeover":
                num_takeovers += 1
                repeat_streak = 0

    # 결과 판정: 에이전트가 Done()을 골라 성공했을 때만 success
    # (최대 step 도달로 환경이 종료한 경우는 마지막 행동이 성공했어도 success가 아님)
    if episode_result == "in_progress":
        ended_with_done = bool(step_logs) and step_logs[-1].get("actor") == "agent" \
            and step_logs[-1].get("action") == "Done()"
        if ended_with_done and step_result and step_result["success"]:
            episode_result = "success"
        elif ended_with_done:
            episode_result = "goal_not_met"
        else:
            episode_result = "max_steps"

    episode_log = {
        "episode_id": episode_id,
        "template": task_data.get("template", "unknown"),
        "level": task_data.get("level"),
        "variant": (answer or {}).get("_variant") or task_data.get("variant", "base"),  # 과제 변형
        "seed": seed,
        "run": run,
        "model": model_name,
        "prompt_condition": prompt_condition,
        "temperature": temperature,
        "oracle_path_length": (answer or {}).get("path_length"),
        "max_steps": max_steps,
        "env": type(env).__name__,
        "result": episode_result,
        "total_steps": step_num,
        "num_failures": num_failures,
        "num_oracle_steps": num_oracle_steps,
        "num_repeat_interventions": num_repeat_interventions,
        "repeat_window": repeat_window,
        "repeat_limit": repeat_limit,
        "stuck_limit": stuck_limit,
        "num_takeovers": num_takeovers,
        "takeover_steps": takeover_steps,
        "retries_before_oracle": retries_before_oracle,
        "tokens": total_tokens,
        "judge_tokens": judge_tokens,
        "steps": step_logs,
    }

    log_path = log_path_for(episode_id, seed, prompt_condition, model_name)
    log_path.parent.mkdir(parents=True, exist_ok=True)
    with open(log_path, "w", encoding="utf-8") as f:
        json.dump(episode_log, f, ensure_ascii=False, indent=2)

    print(f"--- 종료: {episode_result} | 로그: {log_path.name} ---")
    return episode_log


def _state_key(observation):
    # 같은 상태인지 비교용 (observation 전체를 키 순서 고정해서 문자열로)
    return json.dumps(observation, sort_keys=True, ensure_ascii=False)


def log_path_for(episode_id, seed, prompt_condition, model_name):
    # 프롬프트 조건·실행 번호가 다르면 다른 파일 (서로 덮어쓰지 않게)
    return LOG_DIR / f"log_{episode_id}_seed{seed}_{prompt_condition}_{model_name.replace('/', '_')}.json"


def load_task_file(path):
    with open(path, "r", encoding="utf-8") as f:
        data = json.load(f)
    # task만 환경에 넘기고, answer는 로그용으로만 분리 (LLM 프롬프트에는 절대 안 들어감)
    task, answer = data.get("task", data), data.get("answer")
    # 과제 변형 라벨: JSON 어디에 있든 찾아서 로그용으로만 보관 (환경에 보내는 task는 그대로)
    variant = (data.get("variant") or task.get("variant")
               or (data.get("meta") or {}).get("variant") or (answer or {}).get("variant") or "base")
    answer = dict(answer or {})
    answer["_variant"] = variant
    return task, answer


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--levels", nargs="+", type=int, default=[1, 2, 3])
    parser.add_argument("--limit", type=int, default=None, help="레벨별 실행 개수 (테스트용)")
    parser.add_argument("--hand", action="store_true", help="손과제 폴더도 실행")
    parser.add_argument("--dummy", action="store_true", help="API 없이 DummyAgent로 실행")
    parser.add_argument("--model", default=DEFAULT_MODEL)
    parser.add_argument("--temperature", type=float, default=0.2)
    parser.add_argument("--judge", action="store_true", help="매 step LLM 판정관도 실행 (API 호출 2배)")
    parser.add_argument("--env", choices=["mock", "unity"], default="mock",
                        help="mock = Python Mock, unity = TCP로 Unity(또는 mock_server.py)에 연결")
    parser.add_argument("--port", type=int, default=5055)
    parser.add_argument("--skip-existing", action="store_true",
                        help="이미 정상 종료된 로그가 있는 과제는 건너뛰기 (끊긴 수집 이어서 하기)")
    parser.add_argument("--min-interval", type=float, default=4.0,
                        help="Gemini 호출 사이 최소 간격(초). 무료 키 한도에 자주 걸리면 늘리기")
    parser.add_argument("--retries", type=int, default=1,
                        help="연속 몇 번 실패하면 오라클이 개입할지 (기본 1 = 실패 즉시 개입)")
    parser.add_argument("--repeat-window", type=int, default=6,
                        help="반복 감지: 최근 몇 개 상태 안으로 되돌아가면 반복으로 볼지")
    parser.add_argument("--stuck-limit", type=int, default=3,
                        help="같은 실패/반복 개입이 몇 번이면 막혔다고 볼지 (0 = 끄기)")
    parser.add_argument("--takeover-steps", type=int, default=3,
                        help="막혔을 때 오라클이 연속으로 진행할 step 수")
    parser.add_argument("--max-takeovers", type=int, default=0,
                        help="막혔을 때 오라클이 이동을 대신해 줄 최대 횟수 (기본 0 = 바로 stuck으로 종료)")
    parser.add_argument("--repeat-limit", type=int, default=2,
                        help="반복이 몇 번 연속되면 오라클이 개입할지 (0 = 반복 감지 끄기)")
    parser.add_argument("--runs", type=int, default=1,
                        help="과제마다 몇 번 돌릴지 (run마다 선택지 순서만 다름)")
    parser.add_argument("--files", nargs="+", default=None,
                        help="과제 파일을 직접 지정해서 실행 (예: 새 템플릿 확인용). 지정하면 --levels는 무시")
    parser.add_argument("--start-delay", type=float, default=0,
                        help="데모 녹화용: 실행 후 몇 초 기다렸다가 첫 과제를 시작할지 (그 사이 Unity로 화면 전환)")
    parser.add_argument("--intro-delay", type=float, default=0,
                        help="데모 녹화용: 과제마다 시작 화면을 몇 초 보여 준 뒤 첫 행동을 할지")
    parser.add_argument("--prompt", choices=["full", "no_physics"], default="full",
                            help="프롬프트 조건 선택 (full: 전체 물리 규칙 포함, no_physics: 기본 규칙만)")
    args = parser.parse_args()

    import llm_client
    llm_client.MIN_INTERVAL = args.min_interval

    templates = load_templates()
    agent = DummyAgent(prompt_type=args.prompt) if args.dummy else LLMAgent(model_name=args.model, temperature=args.temperature, prompt_type=args.prompt)
    model_name = "dummy" if args.dummy else args.model
    judge = LLMEvaluator(model_name=args.model) if args.judge and not args.dummy else None

    shared_env = None
    if args.env == "unity":
        from unity_env import UnityEnvironment
        shared_env = UnityEnvironment(port=args.port)
        print("Unity 연결:", shared_env.ping())

    if args.start_delay > 0:  # 데모 녹화용 카운트다운
        for left in range(int(args.start_delay), 0, -1):
            print(f"  {left}초 후 시작...")
            time.sleep(1)
        time.sleep(args.start_delay - int(args.start_delay))

    runs = []
    if args.files:  # 과제 파일 직접 지정 (레벨 폴더 대신)
        runs.append(("files", [str(Path(f)) for f in args.files]))
        args.levels = []
    if args.hand:
        runs.append(("hand", sorted(glob.glob(str(HAND_TASK_DIR / "*.json")))))
    for lv in args.levels:
        runs.append((f"L{lv}", sorted(glob.glob(str(TASK_DIR / f"L{lv}" / "*.json")))))

    summary = []
    stopped = False
    for tag, files in runs:
        if stopped:
            break
        if not files:
            print(f"❌ {tag} 과제 파일을 찾지 못했습니다.")
            continue
        if args.limit:
            files = files[: args.limit]
        jobs = [(idx, path, run) for idx, path in enumerate(files, 1) for run in range(args.runs)]
        for idx, path, run in jobs:
            if stopped:
                break
            task, answer = load_task_file(path)
            episode_id = f"ep_{tag}_{idx:03d}" + (f"_r{run}" if args.runs > 1 else "")
            log_path = log_path_for(episode_id, task.get("seed"), args.prompt, model_name)
            if args.skip_existing and log_path.exists():
                try:
                    if json.loads(log_path.read_text(encoding="utf-8")).get("result") != "api_error":
                        print(f"⏭  [{tag} {idx}/{len(files)}] {Path(path).name} (이미 완료)")
                        continue
                except Exception:
                    pass
            print(f"\n🚀 [{tag} {idx}/{len(files)}] {Path(path).name}")
            try:
                log = run_episode(task, answer, templates, agent,
                              episode_id=episode_id, model_name=model_name,
                              temperature=args.temperature, judge=judge,
                              retries_before_oracle=args.retries, env=shared_env,
                              prompt_condition=args.prompt, run=run,
                              repeat_window=args.repeat_window, repeat_limit=args.repeat_limit,
                              stuck_limit=args.stuck_limit, takeover_steps=args.takeover_steps,
                              max_takeovers=args.max_takeovers, intro_delay=args.intro_delay)
            except llm_client.DailyQuotaExceeded as e:
                print(f"\n🛑 Gemini 하루 요청 한도를 다 썼습니다. 여기서 실행을 멈춥니다.\n   {e}")
                print("   한도가 풀린 뒤 같은 명령에 --skip-existing 을 붙이면 이어서 진행됩니다.")
                stopped = True
                break
            summary.append((tag, Path(path).name, log["result"], log["total_steps"], log["num_failures"]))

    print("\n===== 요약 =====")
    for tag, name, res, steps, fails in summary:
        print(f"{tag:5s} {name:22s} {res:14s} steps={steps:3d} fails={fails}")


if __name__ == "__main__":
    main()
