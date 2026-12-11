# -*- coding: utf-8 -*-
"""Unity ↔ Mock 일치 검사 (Unity 개발 중 계속 돌려보는 용도)

같은 과제·같은 행동 순서를 Unity와 Mock에 동시에 보내서
매 step의 validate 결과, step 결과, observation, full_state가 같은지 비교.
validate가 Unity 상태를 바꾸지 않는지도 같이 확인됨 (바꾸면 다음 step에서 차이가 남).

행동 순서: 오라클 정답 행동과 무작위 행동(실패 포함)을 섞어서 사용 (seed 고정).

실행 (Unity Play 중이거나 mock_server.py 실행 중):
    python compare_envs.py --levels 1 2 3 --limit 2
"""

import argparse
import json
import random

from main import (TASK_DIR, MockUnityEnvironment, action_to_step_msg, generate_action_candidates,
                  load_task_file, load_templates, oracle)
from unity_env import UnityEnvironment

# 비교에서 빼는 필드 (안내 문구는 달라도 됨)
IGNORE = {"message"}


def strip(x):
    """비교 전 정리: 안내 문구 제거 + id가 있는 목록(visible, inventory 등)은 id 순으로 정렬
    (목록 순서는 판정에 영향이 없음: 선택지는 섞어서 쓰고, 오라클은 정렬해서 씀)"""
    if isinstance(x, dict):
        return {k: strip(v) for k, v in x.items() if k not in IGNORE}
    if isinstance(x, list):
        items = [strip(v) for v in x]
        if items and all(isinstance(v, dict) and "id" in v for v in items):
            items.sort(key=lambda v: str(v["id"]))
        return items
    return x


def diff(a, b, path=""):
    """다른 부분의 경로 목록 (최대 몇 개만)"""
    out = []
    if isinstance(a, dict) and isinstance(b, dict):
        for k in sorted(set(a) | set(b)):
            if k not in a or k not in b:
                out.append(f"{path}.{k}: {'Unity에 없음' if k not in a else 'Mock에 없음'}")
            else:
                out += diff(a[k], b[k], f"{path}.{k}")
    elif isinstance(a, list) and isinstance(b, list):
        if len(a) != len(b):
            out.append(f"{path}: 길이 {len(a)} vs {len(b)}")
        else:
            for i, (x, y) in enumerate(zip(a, b)):
                out += diff(x, y, f"{path}[{i}]")
    elif a != b:
        out.append(f"{path}: Unity={json.dumps(a, ensure_ascii=False)} / Mock={json.dumps(b, ensure_ascii=False)}")
    return out


def check(label, u, m, problems):
    d = diff(strip(u), strip(m))
    if d:
        problems.append((label, d[:5]))


def run_task(path, unity, templates, rng, oracle_ratio):
    task, _ = load_task_file(path)
    mock = MockUnityEnvironment(templates=templates)
    problems = []

    ru, rm = unity.reset(task), mock.reset(task)
    check("reset", ru, rm, problems)
    step = 0
    while not rm["done"] and step < 60 and not problems:
        step += 1
        cands = generate_action_candidates(rm["observation"], rng=rng)
        msgs = [action_to_step_msg(c) for c in cands]

        # validate는 판정 결과(success, fail_reason)만 비교 (행동 표기 필드는 서버마다 다를 수 있음)
        vu, vm = unity.validate(msgs), mock.validate(msgs)
        pick = lambda v: [{"action": c, "success": r["success"], "fail_reason": r["fail_reason"]}
                          for c, r in zip(cands, v["results"])]
        check(f"step{step} validate", pick(vu), pick(vm), problems)

        plan = oracle(rm["full_state"], rm["full_state"].get("goal"), templates=templates)
        action = plan["next_action"] if plan.get("solvable") and rng.random() < oracle_ratio else rng.choice(cands)
        ru, rm = unity.step(action_to_step_msg(action)), mock.step(action_to_step_msg(action))
        check(f"step{step} {action}", ru, rm, problems)
        # validate가 Unity 상태를 바꿨다면(복원 실패) 이 step 결과에서 차이가 남
    return step, problems


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--levels", nargs="+", type=int, default=[1, 2, 3])
    ap.add_argument("--limit", type=int, default=2)
    ap.add_argument("--port", type=int, default=5055)
    ap.add_argument("--oracle-ratio", type=float, default=0.7, help="오라클 행동을 고를 확률 (나머지는 무작위)")
    ap.add_argument("--seed", type=int, default=0)
    args = ap.parse_args()

    templates = load_templates()
    unity = UnityEnvironment(port=args.port)
    print("연결:", unity.ping())

    total_bad = 0
    for lv in args.levels:
        files = sorted((TASK_DIR / f"L{lv}").glob("*.json"))[: args.limit]
        for p in files:
            rng = random.Random(f"{args.seed}-{p.name}")
            steps, problems = run_task(p, unity, templates, rng, args.oracle_ratio)
            if problems:
                total_bad += 1
                print(f"❌ {p.name}: step {steps}에서 불일치")
                for label, d in problems:
                    print(f"   [{label}]")
                    for line in d:
                        print("     ", line)
            else:
                print(f"✅ {p.name}: {steps} step 모두 일치")
    print("\n결과:", "전부 일치" if total_bad == 0 else f"{total_bad}개 과제에서 불일치")


if __name__ == "__main__":
    main()
