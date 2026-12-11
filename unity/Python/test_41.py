"""
v3 4-1 예시 과제로 Unity 확인
  - 공통 테스트 1: 정답 13 step 실행 → 마지막 Done()이 성공
  - 공통 테스트 2: step 5 상태(4개 실행 후)에서 validate → 4-3 응답과 같은지

※ 아직 obstacle_1이 씬에 없어서 장애물 관련(path_blocked)은 확인 안 됨
※ Unity Play 상태에서 실행
※ 화면으로 보고 싶으면 DELAY를 1~2초로 (0이면 빠르게 판정만)
"""
import time
from unity_env import UnityEnvironment
from mock_env import parse_action

DELAY = 0   # 행동 사이 대기 시간(초). 판정만 볼 거면 0

# ---------- v3 4-1 reset 예시 그대로 ----------
TASK = {
    "template":    "three_rooms_1",
    "level":       3,
    "seed":        1024,
    "instruction": "room_B에 있는 상자를 가져와",
    "goal":        {"holding": "box_1"},
    "max_steps":   39,
    "agent":       {"room": "room_A", "near": "table_1", "carry_limit": 10},
    "door_1":      {"connects": ["room_A", "room_B"], "locked": False, "open": False, "width": 0.9, "zones": {"room_B": 1}},
    "door_2":      {"connects": ["room_B", "room_C"], "locked": True, "key": "key_1", "open": False, "width": 0.9, "zones": {"room_B": 2}},
    "door_3":      {"connects": ["room_A", "room_C"], "locked": False, "open": False, "width": 0.9},
    "table_1":     {"room": "room_A"},
    "drawer_1":    {"room": "room_A", "open": False, "width": 0.4},
    "table_2":     {"room": "room_B", "zone": 2},
    "obstacle_1":  {"room": "room_B", "between": [1, 2], "label": "낮은 칸막이", "gap": 0.0},
    "key_1":       {"room": "room_A", "in": "drawer_1", "weight": 0.1, "width": 0.05},
    "box_1":       {"room": "room_B", "on": "table_2", "zone": 2, "weight": 8, "width": 0.7},
}

# ---------- 4-1 오라클 정답 경로 ----------
PATH = [
    "MoveTo(drawer_1)",
    "Open(drawer_1)",
    "PickUp(key_1)",
    "MoveTo(door_3)",
    # ↑ 여기까지 4개 실행한 상태 = step 5 (key_1 들고 door_3 앞)
    "Open(door_3)",
    "MoveTo(room_C)",
    "MoveTo(door_2)",
    "Unlock(door_2, key_1)",
    "Open(door_2)",
    "MoveTo(room_B)",
    "MoveTo(table_2)",
    "PickUp(box_1)",
    "Done()",
]

# ---------- 4-3 validate 예시 (step 5 상태) ----------
VALIDATE_ACTIONS = ["Open(door_3)", "Unlock(door_1, key_1)", "MoveTo(room_C)"]
VALIDATE_EXPECT  = [(True, None), (False, "too_far"), (False, "door_closed")]


def to_msg(a):
    m = dict(parse_action(a))
    m.pop("type", None)
    return m


def main():
    env = UnityEnvironment()
    env.reset(TASK)
    print("reset 완료\n")

    all_ok = True
    last = None
    for i, a in enumerate(PATH, start=1):
        # step 5 직전에 validate 확인
        if i == 5:
            r = env.validate([to_msg(x) for x in VALIDATE_ACTIONS])
            print("\n  [공통 테스트 2] step 5 validate")
            for x, res, (es, ef) in zip(VALIDATE_ACTIONS, r["results"], VALIDATE_EXPECT):
                ok = (res["success"] == es and res["fail_reason"] == ef)
                all_ok &= ok
                print(f"    {'✓' if ok else '✗'} {x:24} → {res['success']} {res['fail_reason']}"
                      f"   (기대: {es} {ef})")
            print()

        last = env.step(parse_action(a))
        mark = "✓" if last["success"] else "✗"
        if not last["success"]:
            all_ok = False
        print(f"  {mark} step {i:2} {a:24} → {last['success']} {last['fail_reason']}")
        if DELAY:
            time.sleep(DELAY)

    print("\n  [공통 테스트 1] 마지막 Done():",
          "성공 ✓" if (last["success"] and last["done"]) else "실패 ✗")
    print("\n전체:", "통과 ✓" if all_ok else "문제 있음 ✗")
    env.close()


if __name__ == "__main__":
    main()
