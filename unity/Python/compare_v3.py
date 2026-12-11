"""
Mock v3 ↔ Unity 일치성 테스트
  사용: python3 compare_v3.py              (기본 시나리오 + 무작위 행동 5 에피소드)
        python3 compare_v3.py 20           (무작위 행동 20 에피소드)

준비
  - mock_env.py를 Mock v3로 교체 (MockUnityEnvironment, parse_action 이 있어야 함)
  - Unity Play (Show Movement 꺼도 됨)
  - 같은 폴더에 unity_env.py, test_41.py, test_common.py (+ 있으면 hand_tasks/)

비교하는 것 (매 step)
  1. 선택지 전체 validate 결과 (성공/실패 코드)
  2. 실행한 행동의 결과 (성공/실패 코드)
  3. observation, full_state (순서·null/빈 칸 차이는 무시하고 내용만)
"""
import copy
import glob
import json
import os
import random
import sys

from unity_env import UnityEnvironment
from mock_env import MockUnityEnvironment, parse_action
from test_41 import TASK, PATH
from test_common import make_options, task_with, to_msg

SHOW_DETAIL = 5   # 시나리오마다 자세히 보여줄 불일치 개수


# ---------------- Mock 쪽 validate 호출 (Mock 구현 방식에 맞춰 자동 선택) ----------------
def mock_validate(mock, actions):
    if hasattr(mock, "validate"):
        try:
            return mock.validate({"type": "validate", "actions": actions})
        except TypeError:
            return mock.validate(actions)
    return mock.step({"type": "validate", "actions": actions})


# ---------------- 비교용 정리 ----------------
def norm(x):
    """순서·표기 차이 없애기: null/빈 칸 제거, 숫자 반올림, 목록은 id(또는 값) 순 정렬"""
    if isinstance(x, dict):
        return {k: norm(v) for k, v in sorted(x.items()) if v is not None and k != "message"}
    if isinstance(x, list):
        items = [norm(v) for v in x]
        if all(isinstance(v, dict) and "id" in v for v in items):
            return sorted(items, key=lambda v: v["id"])
        if all(isinstance(v, (str, int, float)) for v in items):
            return items   # holding, connects, between 등은 순서 유지
        return items
    if isinstance(x, float):
        return round(x, 3)
    return x


def diff(a, b, path=""):
    """두 값의 다른 곳을 '경로: mock=… / unity=…' 목록으로"""
    out = []
    if isinstance(a, dict) and isinstance(b, dict):
        for k in sorted(set(a) | set(b)):
            out += diff(a.get(k), b.get(k), f"{path}.{k}" if path else k)
    elif isinstance(a, list) and isinstance(b, list) and len(a) == len(b) \
            and all(isinstance(v, dict) for v in a + b):
        for i, (x, y) in enumerate(zip(a, b)):
            key = x.get("id", i)
            out += diff(x, y, f"{path}[{key}]")
    elif a != b:
        out.append(f"{path}: mock={json.dumps(a, ensure_ascii=False)} / unity={json.dumps(b, ensure_ascii=False)}")
    return out


def code(r):
    return "OK" if r.get("success") else r.get("fail_reason")


def pattern(p):
    """불일치 한 줄을 '원인' 단위로: 어느 칸이 다른지 / 어느 행동 판정이 다른지"""
    import re
    m = re.search(r"(observation|full_state)\s+([^:]+):", p)
    if m:
        return f"{m.group(1)} {m.group(2).strip()}"
    m = re.search(r"validate (\w+)\(", p)
    if m:
        return f"validate {m.group(1)} 판정"
    m = re.search(r"step \d+ (\w+)\(", p)
    if m:
        return f"step {m.group(1)} 판정"
    return p[:60]


# ---------------- 한 에피소드 비교 ----------------
def run_episode(name, task, mock, unity, actions=None, random_steps=0, rng=None):
    """actions: 정해진 행동 목록 / random_steps: 선택지 중 무작위로 고르기"""
    problems = []
    rm, ru = mock.reset(copy.deepcopy(task)), unity.reset(copy.deepcopy(task))
    problems += [f"reset observation  {d}" for d in diff(norm(rm.get("observation")), norm(ru.get("observation")))]
    problems += [f"reset full_state   {d}" for d in diff(norm(rm.get("full_state")), norm(ru.get("full_state")))]

    last_u = ru
    n = len(actions) if actions else random_steps
    for i in range(n):
        # 1) 선택지 전체 validate
        opts = make_options(last_u["observation"])
        msgs = [to_msg(o) for o in opts]
        vm = mock_validate(mock, copy.deepcopy(msgs)).get("results", [])
        vu = unity.validate(msgs).get("results", [])
        for o, x, y in zip(opts, vm, vu):
            if code(x) != code(y):
                problems.append(f"step {i+1} validate {o}: mock={code(x)} / unity={code(y)}")
        if len(vm) != len(vu):
            problems.append(f"step {i+1} validate 결과 개수: mock={len(vm)} / unity={len(vu)}")

        # 2) 행동 실행
        a = actions[i] if actions else rng.choice(opts)
        sm, su = mock.step(parse_action(a)), unity.step(parse_action(a))
        if code(sm) != code(su):
            problems.append(f"step {i+1} {a}: mock={code(sm)} / unity={code(su)}")

        # 3) 상태
        problems += [f"step {i+1} {a} observation  {d}"
                     for d in diff(norm(sm.get("observation")), norm(su.get("observation")))]
        problems += [f"step {i+1} {a} full_state   {d}"
                     for d in diff(norm(sm.get("full_state")), norm(su.get("full_state")))]

        last_u = su
        if su.get("done") or sm.get("done"):
            if bool(su.get("done")) != bool(sm.get("done")):
                problems.append(f"step {i+1} {a} done: mock={sm.get('done')} / unity={su.get('done')}")
            break

    mark = "✓" if not problems else "✗"
    print(f"  {mark} {name}" + ("" if not problems else f"  — 불일치 {len(problems)}개"))
    for p in problems[:SHOW_DETAIL]:
        print(f"      ↳ {p}")
    if len(problems) > SHOW_DETAIL:
        print(f"      ↳ ... 외 {len(problems) - SHOW_DETAIL}개")
    return problems


# ---------------- 시나리오 ----------------
def scenarios():
    s = [("4-1 정답 경로", TASK, PATH)]

    s.append(("room_B 구역 1에서 시작 (path_blocked)",
              task_with(agent={"room": "room_B", "near": "door_1", "carry_limit": 10}),
              ["MoveTo(table_2)", "MoveTo(door_2)", "MoveTo(room_C)", "Open(door_1)", "MoveTo(room_A)"]))

    s.append(("too_heavy",
              task_with(box_1={"room": "room_A", "on": "table_1", "weight": 12, "width": 0.7}),
              ["PickUp(box_1)", "MoveTo(drawer_1)"]))

    s.append(("too_big 서랍",
              task_with(box_1={"room": "room_A", "on": "table_1", "weight": 8, "width": 0.7}),
              ["PickUp(box_1)", "MoveTo(drawer_1)", "Open(drawer_1)", "Put(box_1, drawer_1)", "Put(box_1, table_1)"]))

    t = task_with(box_1={"room": "room_A", "on": "table_1", "weight": 8, "width": 1.0})
    t["door_1"] = dict(t["door_1"], open=True)
    s.append(("too_big 문", t, ["PickUp(box_1)", "MoveTo(room_B)", "MoveTo(door_3)"]))

    s.append(("미끼 열쇠 key_2 (wrong_key)",
              task_with(key_2={"room": "room_A", "on": "table_1", "weight": 0.1, "width": 0.05}),
              ["PickUp(key_2)", "MoveTo(door_3)", "Open(door_3)", "MoveTo(room_C)",
               "MoveTo(door_2)", "Unlock(door_2, key_2)"]))

    # 템플릿 2·3 시나리오 (있으면)
    try:
        from test_templates_23 import TEMPLATE_SCENARIOS
        s += TEMPLATE_SCENARIOS
    except ImportError:
        pass

    # 손 과제 (있으면)
    for f in sorted(glob.glob(os.path.join("hand_tasks", "*.json"))):
        with open(f, encoding="utf-8") as fp:
            data = json.load(fp)
        ans = data.get("answer", {})
        if ans.get("solvable", True) and ans.get("path"):
            s.append((f"손 과제 {os.path.basename(f)}", data["task"], ans["path"]))
    return s


def main():
    n_random = int(sys.argv[1]) if len(sys.argv) > 1 else 5
    mock, unity = MockUnityEnvironment(), UnityEnvironment()
    total = []

    print("\n[정해진 시나리오]")
    for name, task, actions in scenarios():
        total += run_episode(name, task, mock, unity, actions=actions)

    print(f"\n[무작위 행동] 4-1 과제에서 선택지 중 무작위로 30 step × {n_random} 에피소드 (실패 행동 포함)")
    for k in range(n_random):
        rng = random.Random(1000 + k)
        total += run_episode(f"무작위 seed {1000 + k}", TASK, mock, unity, random_steps=30, rng=rng)

    unity.close()

    print(f"\n총 불일치 {len(total)}개")
    if total:
        # 종류별로 묶어서 어디부터 볼지
        kinds = {}
        for p in total:
            k = "validate" if " validate " in p else ("observation" if "observation" in p
                 else ("full_state" if "full_state" in p else "판정"))
            kinds[k] = kinds.get(k, 0) + 1
        print("  종류별:", ", ".join(f"{k} {v}" for k, v in kinds.items()))
        print("  → 판정·validate 불일치부터 확인 (규칙 해석 차이) / observation·full_state는 형식 차이일 가능성이 큼")

        # 같은 원인끼리 묶기 (step 번호·값은 빼고 '어느 칸'이 다른지만)
        groups = {}
        for p in total:
            g = pattern(p)
            if g not in groups:
                groups[g] = [0, p]
            groups[g][0] += 1
        print(f"\n원인별로 묶으면 {len(groups)}가지 (많은 순)")
        for g, (cnt, example) in sorted(groups.items(), key=lambda x: -x[1][0]):
            print(f"  {cnt:4}회  {g}")
            print(f"         예) {example[:160]}")


if __name__ == "__main__":
    main()
