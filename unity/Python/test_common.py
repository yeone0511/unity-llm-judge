"""
공통 테스트 (형식 문서 v3) — Unity Play 상태에서 실행
  1. 4-1 정답 13 step → 마지막 Done() 성공
  2. step 5 validate → 4-3 응답과 같음 (+ validate 전후로 상태가 그대로인지)
  3. step 5 선택지 → 13개
  4. room_B 구역 1에서 MoveTo(table_2) → path_blocked
  + 추가 확인: 물건으로 MoveTo, too_heavy, too_big(서랍·문), 과제에 없는 물건 숨김, key_2 생성

필요: 같은 폴더에 unity_env.py, mock_env.py, test_41.py
"""
import copy
from unity_env import UnityEnvironment
from mock_env import parse_action
from test_41 import TASK, PATH, VALIDATE_ACTIONS, VALIDATE_EXPECT, to_msg

results = []


def check(name, ok, detail=""):
    results.append(ok)
    print(f"  {'✓' if ok else '✗'} {name}" + (f"  ({detail})" if detail else ""))


def make_options(obs):
    """형식 문서 7번 선택지 생성 (종류로만 거름, 상태로는 안 거름)"""
    kind = lambda i: i.rsplit("_", 1)[0]
    vis = obs["visible"]
    near = obs.get("near")
    places = [v["id"] for v in vis if kind(v["id"]) in ("table", "shelf", "drawer")]
    doors = [v["id"] for v in vis if kind(v["id"]) == "door"]
    drawers = [p for p in places if kind(p) == "drawer"]
    items = [v["id"] for v in vis if kind(v["id"]) in ("key", "apple", "mug", "box", "flashlight")]
    held = [i["id"] for i in obs["inventory"]]
    keys = [h for h in held if kind(h) == "key"]
    rooms = sorted({v["leads_to"] for v in vis if kind(v["id"]) == "door"})

    opts = [f"MoveTo({x})" for x in places + doors if x != near]
    opts += [f"MoveTo({r})" for r in rooms]
    opts += [f"PickUp({x})" for x in items]
    opts += [f"Open({x})" for x in doors + drawers]
    opts += [f"Unlock({d}, {k})" for d in doors for k in keys]
    opts += [f"Put({h}, {p})" for h in held for p in places]
    opts.append("Done()")
    return opts


def validate_one(env, action):
    r = env.validate([to_msg(action)])["results"][0]
    return r["success"], r["fail_reason"]


def task_with(**changes):
    t = copy.deepcopy(TASK)
    for k, v in changes.items():
        if v is None:
            t.pop(k, None)
        else:
            t[k] = v
    return t


def main():
    env = UnityEnvironment()

    # ---------------- 1·2·3: 4-1 과제 ----------------
    print("\n[공통 테스트 1·2·3] 4-1 과제")
    r = env.reset(TASK)
    ids = [v["id"] for v in r["observation"]["visible"]]
    check("과제에 없는 물건(apple_1, mug_1)은 안 보임", "apple_1" not in ids and "mug_1" not in ids, f"visible={ids}")
    check("닫힌 서랍 안 key_1도 보임", "key_1" in ids)

    last = None
    for i, a in enumerate(PATH, start=1):
        if i == 5:
            before = env.validate([])  # 상태 확인용 빈 validate
            res = env.validate([to_msg(x) for x in VALIDATE_ACTIONS])["results"]
            same = all(x["success"] == es and x["fail_reason"] == ef
                       for x, (es, ef) in zip(res, VALIDATE_EXPECT))
            check("[2] step 5 validate = 4-3 응답", same,
                  ", ".join(f"{a2}→{x['fail_reason'] or 'OK'}" for a2, x in zip(VALIDATE_ACTIONS, res)))

            # validate가 상태를 안 바꿨는지: 같은 행동을 한 번 더 validate해서 결과가 같으면 OK
            res2 = env.validate([to_msg(x) for x in VALIDATE_ACTIONS])["results"]
            check("[2] validate 전후 상태 그대로", [x["fail_reason"] for x in res] == [x["fail_reason"] for x in res2])

            opts = make_options(last["observation"])
            check("[3] step 5 선택지 13개", len(opts) == 13, f"{len(opts)}개")

        last = env.step(parse_action(a))
        if not last["success"] and not a.startswith("Done"):
            check(f"[1] step {i} {a}", False, last["fail_reason"])
            break
    check("[1] 13 step 후 Done() 성공", bool(last and last["success"] and last["done"]))

    # ---------------- 4: 구역 ----------------
    print("\n[공통 테스트 4] room_B 구역 1 (door_1 앞)")
    env.reset(task_with(agent={"room": "room_B", "near": "door_1", "carry_limit": 10}))
    for action, expect in [
        ("MoveTo(table_2)", "path_blocked"),
        ("MoveTo(door_2)",  "path_blocked"),
        ("MoveTo(room_C)",  "path_blocked"),   # door_2가 다른 구역
        ("MoveTo(room_A)",  "door_closed"),    # door_1은 같은 구역, 닫혀 있음
    ]:
        ok, fr = validate_one(env, action)
        check(f"{action} → {expect}", fr == expect, fr or "성공")

    # ---------------- 추가 확인 ----------------
    print("\n[추가] 규칙 확인")
    env.reset(TASK)
    ok, fr = validate_one(env, "MoveTo(box_1)")
    check("MoveTo(물건) → invalid_action", fr == "invalid_action", fr or "성공")
    ok, fr = validate_one(env, "MoveTo(room_A)")
    check("MoveTo(지금 방) → invalid_action", fr == "invalid_action", fr or "성공")

    # too_heavy: 12kg 상자를 table_1에
    env.reset(task_with(box_1={"room": "room_A", "on": "table_1", "weight": 12, "width": 0.7}))
    ok, fr = validate_one(env, "PickUp(box_1)")
    check("PickUp(12kg) → too_heavy", fr == "too_heavy", fr or "성공")

    # too_big(서랍): 0.7 상자를 0.4 서랍에
    env.reset(task_with(box_1={"room": "room_A", "on": "table_1", "weight": 8, "width": 0.7}))
    for a in ["PickUp(box_1)", "MoveTo(drawer_1)", "Open(drawer_1)"]:
        env.step(parse_action(a))
    ok, fr = validate_one(env, "Put(box_1, drawer_1)")
    check("Put(폭 0.7, 서랍 0.4) → too_big", fr == "too_big", fr or "성공")

    # too_big(문): 폭 1.0 상자로 폭 0.9 문 통과
    t = task_with(box_1={"room": "room_A", "on": "table_1", "weight": 8, "width": 1.0})
    t["door_1"] = dict(t["door_1"], open=True)
    env.reset(t)
    env.step(parse_action("PickUp(box_1)"))
    ok, fr = validate_one(env, "MoveTo(room_B)")
    check("MoveTo(room_B) 폭 1.0 들고 → too_big", fr == "too_big", fr or "성공")

    # 폭 0.7은 통과
    t = task_with(box_1={"room": "room_A", "on": "table_1", "weight": 8, "width": 0.7})
    t["door_1"] = dict(t["door_1"], open=True)
    env.reset(t)
    env.step(parse_action("PickUp(box_1)"))
    ok, fr = validate_one(env, "MoveTo(room_B)")
    check("MoveTo(room_B) 폭 0.7 들고 → 성공", ok, fr or "성공")

    # key_2 생성 (씬에 없는 ID)
    r = env.reset(task_with(key_2={"room": "room_A", "on": "table_1", "weight": 0.1, "width": 0.05}))
    ids = [v["id"] for v in r["observation"]["visible"]]
    check("씬에 없는 key_2도 프리팹으로 생성됨", "key_2" in ids, f"visible={ids}")

    env.close()
    print(f"\n결과: {sum(results)}/{len(results)} 통과")


if __name__ == "__main__":
    main()
