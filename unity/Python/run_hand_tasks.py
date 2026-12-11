"""
손 과제 폴더를 통째로 Unity에서 실행 — 정답 경로가 끝까지 성공하는지 확인
  사용: python3 run_hand_tasks.py hand_tasks/

파일 형식 (과제 하나 = 파일 하나)
  {"task": {...4-1 형식...}, "answer": {"solvable": true, "path": [...], "path_length": 13}}
  풀 수 없는 과제는 "solvable": false (Unity는 건너뜀, 오라클 확인용)
"""
import glob
import json
import os
import sys

from unity_env import UnityEnvironment
from mock_env import parse_action


def run_one(env, path_file):
    with open(path_file, encoding="utf-8") as f:
        data = json.load(f)
    task, ans = data["task"], data.get("answer", {})
    name = os.path.basename(path_file)

    if not ans.get("solvable", True):
        print(f"  - {name}: 풀 수 없는 과제 (건너뜀, 오라클에서 solvable: false 확인)")
        return None

    path = ans.get("path", [])
    if ans.get("path_length") not in (None, len(path)):
        print(f"  ! {name}: path_length({ans['path_length']})와 실제 경로 길이({len(path)})가 다름")

    r = env.reset(task)
    if not r.get("success", False):
        print(f"  ✗ {name}: reset 실패 — {r.get('message')}")
        return False

    last = None
    for i, a in enumerate(path, start=1):
        last = env.step(parse_action(a))
        if not last["success"]:
            print(f"  ✗ {name}: step {i} {a} → {last['fail_reason']} ({last['message']})")
            return False

    if not (last and last["done"]):
        print(f"  ✗ {name}: 경로는 다 성공했지만 에피소드가 끝나지 않음 (마지막이 Done()인지 확인)")
        return False

    print(f"  ✓ {name}: {len(path)} step 성공")
    return True


def main():
    folder = sys.argv[1] if len(sys.argv) > 1 else "hand_tasks"
    files = sorted(glob.glob(os.path.join(folder, "*.json")))
    if not files:
        print(f"{folder}/ 에 json 파일이 없습니다")
        return

    env = UnityEnvironment()
    results = [run_one(env, f) for f in files]
    env.close()

    ran = [r for r in results if r is not None]
    print(f"\n결과: {sum(ran)}/{len(ran)} 성공 (풀 수 없는 과제 {results.count(None)}개 건너뜀)")


if __name__ == "__main__":
    main()
