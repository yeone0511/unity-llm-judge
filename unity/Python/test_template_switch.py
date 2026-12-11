"""
템플릿 전환 테스트 — reset의 template 값에 따라 세트장이 바뀌는지
  사용: python3 test_template_switch.py

준비: EnvManager의 Template Prefabs에 three_rooms_1, three_rooms_2 등록, Unity Play
"""
import copy
from unity_env import UnityEnvironment
from mock_env import parse_action
from test_41 import TASK, PATH

results = []


def check(name, ok, detail=""):
    results.append(ok)
    print(f"  {'✓' if ok else '✗'} {name}" + (f"  ({detail})" if detail else ""))


def with_template(name):
    t = copy.deepcopy(TASK)
    t["template"] = name
    return t


def main():
    env = UnityEnvironment()

    r = env.reset(with_template("three_rooms_1"))
    d = env.debug_objects()
    check("three_rooms_1으로 reset", r.get("success") and d.get("template") == "three_rooms_1", d.get("template"))

    r = env.reset(with_template("three_rooms_2"))
    d = env.debug_objects()
    check("three_rooms_2로 전환", r.get("success") and d.get("template") == "three_rooms_2",
          d.get("template") if r.get("success") else r.get("message"))
    ids = [o["id"] for o in d.get("objects", [])]
    check("전환 후 중복 ID 없음", len(ids) == len(set(ids)), f"{len(ids)}개")

    r = env.reset(with_template("three_rooms_1"))
    d = env.debug_objects()
    check("다시 three_rooms_1으로", r.get("success") and d.get("template") == "three_rooms_1", d.get("template"))

    last = None
    for a in PATH:
        last = env.step(parse_action(a))
        if not last["success"]:
            break
    check("돌아온 뒤 4-1 정답 13 step 성공", bool(last and last["success"] and last["done"]),
          "" if last and last["success"] else f"{last['fail_reason']}")

    r = env.reset(with_template("no_such_template"))
    check("없는 template → 실패 응답", r.get("success") is False and r.get("fail_reason") == "invalid_template",
          r.get("fail_reason"))

    env.close()
    print(f"\n결과: {sum(results)}/{len(results)} 통과")


if __name__ == "__main__":
    main()
