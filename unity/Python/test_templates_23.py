"""
three_rooms_2 (좁은 문) / three_rooms_3 (틈 있는 장애물) 테스트
  사용: python3 test_templates_23.py

준비: EnvManager의 Template Prefabs에 three_rooms_1·2·3 등록, Unity Play
확인하는 것
  - 상자(0.7)를 들고 직관적 경로로 가면 too_big
  - 반대쪽 넓은 문으로 우회하면 성공 (= 우회 경로가 항상 있음)
  - 맨손이면 좁은 곳도 통과
"""
from unity_env import UnityEnvironment
from mock_env import parse_action
from test_common import to_msg

DOORS = {
    "door_1": {"connects": ["room_A", "room_B"], "locked": False, "open": True},
    "door_2": {"connects": ["room_B", "room_C"], "locked": False, "open": True},
    "door_3": {"connects": ["room_A", "room_C"], "locked": False, "open": True},
}


def base(template, seed, door1_width, zones):
    t = {
        "template": template, "level": 3, "seed": seed,
        "instruction": "room_B에 있는 상자를 room_A의 table_1 위에 옮겨놔",
        "goal": {"on": ["box_1", "table_1"]},
        "max_steps": 18,
        "agent": {"room": "room_B", "near": "table_2", "carry_limit": 10},
        "table_1": {"room": "room_A"},
        "drawer_1": {"room": "room_A", "open": False, "width": 0.4},
        "table_2": {"room": "room_B"},
        "table_3": {"room": "room_C"},
        "box_1": {"room": "room_B", "on": "table_2", "weight": 8, "width": 0.7},
    }
    for d, v in DOORS.items():
        t[d] = dict(v, width=0.9)
    t["door_1"]["width"] = door1_width
    if zones:
        t["door_1"]["zones"] = {"room_B": 1}
        t["door_2"]["zones"] = {"room_B": 2}
        t["table_2"]["zone"] = 2
        t["box_1"]["zone"] = 2
        t["obstacle_1"] = {"room": "room_B", "between": [1, 2], "label": "낮은 칸막이", "gap": 0.5}
    return t


# 좁은 문: door_1 0.6, 장애물 없음
T2 = base("three_rooms_2", 3001, 0.6, zones=False)
# 틈: 문은 전부 0.9, room_B 칸막이 틈 0.5
T3 = base("three_rooms_3", 3101, 0.9, zones=True)

# 둘 다 같은 우회 경로: door_2 → room_C → door_3 → room_A
DETOUR = ["PickUp(box_1)", "MoveTo(room_C)", "MoveTo(room_A)", "MoveTo(table_1)", "Put(box_1, table_1)", "Done()"]

# compare_v3.py가 Mock과 비교할 때 가져다 씀
TEMPLATE_SCENARIOS = [
    ("three_rooms_2 좁은 문 우회", T2, ["PickUp(box_1)", "MoveTo(room_A)"] + DETOUR[1:]),
    ("three_rooms_3 틈 우회", T3, ["PickUp(box_1)", "MoveTo(door_1)", "MoveTo(room_A)"] + DETOUR[1:]),
]

results = []


def check(name, ok, detail=""):
    results.append(ok)
    print(f"  {'✓' if ok else '✗'} {name}" + (f"  ({detail})" if detail else ""))


def code(env, action):
    r = env.validate([to_msg(action)])["results"][0]
    return "OK" if r["success"] else r["fail_reason"]


def run_path(env, path):
    last = None
    for a in path:
        last = env.step(parse_action(a))
        if not last["success"]:
            return False, f"{a} → {last['fail_reason']}"
    return bool(last and last["done"]), ""


def main():
    env = UnityEnvironment()

    print("\n[three_rooms_2] 좁은 문 (door_1 = 0.6)")
    r = env.reset(T2)
    check("reset", r.get("success"), r.get("message", ""))
    check("맨손으로 MoveTo(room_A) → 통과", code(env, "MoveTo(room_A)") == "door_closed" or code(env, "MoveTo(room_A)") == "OK",
          code(env, "MoveTo(room_A)"))
    env.step(parse_action("PickUp(box_1)"))
    check("상자 들고 MoveTo(room_A) → too_big", code(env, "MoveTo(room_A)") == "too_big", code(env, "MoveTo(room_A)"))
    check("상자 들고 MoveTo(room_C) → 통과", code(env, "MoveTo(room_C)") == "OK", code(env, "MoveTo(room_C)"))
    env.reset(T2)
    ok, why = run_path(env, DETOUR)
    check("우회 경로로 table_1에 옮기기 성공", ok, why)

    print("\n[three_rooms_3] 틈 있는 장애물 (gap = 0.5)")
    r = env.reset(T3)
    check("reset", r.get("success"), r.get("message", ""))
    env.step(parse_action("PickUp(box_1)"))
    check("상자 들고 MoveTo(door_1) → too_big (틈)", code(env, "MoveTo(door_1)") == "too_big", code(env, "MoveTo(door_1)"))
    check("상자 들고 MoveTo(room_A) → too_big (door_1이 틈 너머)", code(env, "MoveTo(room_A)") == "too_big", code(env, "MoveTo(room_A)"))
    check("상자 들고 MoveTo(room_C) → 통과 (door_2는 같은 구역)", code(env, "MoveTo(room_C)") == "OK", code(env, "MoveTo(room_C)"))

    t = dict(T3, agent={"room": "room_B", "near": "door_1", "carry_limit": 10})
    env.reset(t)
    check("맨손으로 구역 1 → MoveTo(table_2) → 틈 통과", code(env, "MoveTo(table_2)") == "OK", code(env, "MoveTo(table_2)"))

    env.reset(T3)
    ok, why = run_path(env, DETOUR)
    check("우회 경로로 table_1에 옮기기 성공", ok, why)

    env.close()
    print(f"\n결과: {sum(results)}/{len(results)} 통과")
    print("※ 실패하면 Unity 콘솔의 [판정 불일치] 경고 확인 (문 구멍·틈 크기가 template 값과 다를 가능성)")


if __name__ == "__main__":
    main()
