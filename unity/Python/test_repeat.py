"""
연속 실행 테스트 — 과제를 여러 번 연달아 돌려도 매번 같은 결과가 나오는지, 얼마나 빠른지
  사용: python3 test_repeat.py          (기본 100 에피소드)
        python3 test_repeat.py 30       (30 에피소드)

※ Unity의 EnvManager에서 Show Movement를 끄고 실행 (연출 없이 판정 속도만)
※ 같은 폴더에 unity_env.py, mock_env.py, test_41.py, test_common.py 필요

확인하는 것
  1. 같은 과제면 reset 직후 observation이 매번 똑같은지 (이전 과제 흔적이 남지 않는지)
  2. 정답 경로가 매번 성공하는지
  3. 과제 종류를 바꿔도 물건이 안 남는지 (key_2를 썼다가 다음 과제에서 사라지는지 등)
  4. 메시지 하나(reset / step / validate)에 걸리는 시간
"""
import copy
import json
import sys
import time

from unity_env import UnityEnvironment
from mock_env import parse_action
from test_41 import TASK, PATH
from test_common import make_options, task_with, to_msg

# ---------------- 번갈아 돌릴 과제들 ----------------
APPLE_TASK = copy.deepcopy(TASK)
for k in ["box_1", "key_1"]:
    APPLE_TASK.pop(k)
APPLE_TASK.update({
    "instruction": "room_A에 있는 사과를 table_1 위에 올려놔",
    "goal": {"on": ["apple_1", "table_1"]},
    "max_steps": 18,
    "apple_1": {"room": "room_A", "in": "drawer_1", "weight": 0.3, "width": 0.08},
})
APPLE_PATH = ["MoveTo(drawer_1)", "Open(drawer_1)", "PickUp(apple_1)",
              "MoveTo(table_1)", "Put(apple_1, table_1)", "Done()"]

VARIANTS = [
    ("4-1 기본", TASK, PATH),
    ("4-1 + 미끼 열쇠 key_2", task_with(key_2={"room": "room_A", "on": "table_1", "weight": 0.1, "width": 0.05}), PATH),
    ("사과 옮기기 (on 목표)", APPLE_TASK, APPLE_PATH),
]


class Timer:
    def __init__(self):
        self.t = {"reset": [], "step": [], "validate": []}

    def run(self, kind, fn, *args):
        s = time.perf_counter()
        r = fn(*args)
        self.t[kind].append((time.perf_counter() - s) * 1000)
        return r

    def report(self):
        print("\n메시지 하나당 걸린 시간 (ms)")
        for k, v in self.t.items():
            if v:
                v = sorted(v)
                print(f"  {k:8} 평균 {sum(v)/len(v):6.1f}  중앙 {v[len(v)//2]:6.1f}  최대 {v[-1]:6.1f}  ({len(v)}회)")


def main():
    n = int(sys.argv[1]) if len(sys.argv) > 1 else 100
    env = UnityEnvironment()
    timer = Timer()

    if env.debug_objects().get("use_geometry") is None:
        print("※ EnvManager v3가 아닌 것 같아요 (debug에 use_geometry 없음)")

    first_obs = {}          # 과제 종류별 첫 reset observation
    problems = []
    start = time.perf_counter()

    for ep in range(1, n + 1):
        name, task, path = VARIANTS[(ep - 1) % len(VARIANTS)]

        r = timer.run("reset", env.reset, task)
        obs = json.dumps(r["observation"], sort_keys=True, ensure_ascii=False)
        if name not in first_obs:
            first_obs[name] = obs
        elif obs != first_obs[name]:
            problems.append(f"ep {ep} [{name}] reset 직후 observation이 처음과 다름 (이전 과제 흔적?)")

        last = r
        for i, a in enumerate(path, start=1):
            # 파이프라인처럼: 선택지 전체 validate → 행동 실행
            opts = make_options(last["observation"])
            timer.run("validate", env.validate, [to_msg(o) for o in opts])
            last = timer.run("step", env.step, parse_action(a))
            if not last["success"]:
                problems.append(f"ep {ep} [{name}] step {i} {a} → {last['fail_reason']}")
                break
        else:
            if not last["done"]:
                problems.append(f"ep {ep} [{name}] 마지막 Done() 후 에피소드가 안 끝남")

        if ep % 10 == 0 or ep == n:
            print(f"  {ep}/{n} 에피소드  (문제 {len(problems)}개, {time.perf_counter() - start:.1f}초)")

    total = time.perf_counter() - start
    env.close()

    print(f"\n총 {n} 에피소드, {total:.1f}초 (에피소드당 {total / n:.2f}초)")
    timer.report()

    if problems:
        print(f"\n문제 {len(problems)}개 (처음 10개)")
        for p in problems[:10]:
            print("  ✗", p)
    else:
        print("\n✓ 문제 없음 — 매번 같은 결과, 이전 과제 흔적 없음")


if __name__ == "__main__":
    main()
