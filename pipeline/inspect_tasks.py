# -*- coding: utf-8 -*-
"""과제 구성 점검: 과제마다 어떤 제약 상황이 들어 있는지 표로 출력

형식 문서 13-2에서 기대하는 실패가 과제 구성상 '나올 수 있는지'를 본다.
(LLM이 틀리는지가 아니라, 그런 상황 자체가 과제에 있는지)

실행:
    python inspect_tasks.py                 # oracle_verified_tasks 전체
    python inspect_tasks.py --levels 3      # L3만
"""

import argparse
import json
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TASK_DIR = ROOT / "12_task_generator" / "oracle_verified_tasks"


def kind(oid):
    p = oid.split("_")[0]
    if p in ("door", "drawer", "key", "obstacle", "agent", "goal"):
        return p
    return "furniture" if p in ("table", "shelf", "desk", "counter") else "item"


def inspect(task):
    agent = task.get("agent", {})
    carry = agent.get("carry_limit", 10)
    objs = {k: v for k, v in task.items() if isinstance(v, dict) and k not in ("agent", "goal")}
    doors = {k: v for k, v in objs.items() if kind(k) == "door"}
    keys = [k for k in objs if kind(k) == "key"]
    items = {k: v for k, v in objs.items() if kind(k) in ("key", "item")}
    drawers = {k: v for k, v in objs.items() if kind(k) == "drawer"}
    obstacles = {k: v for k, v in objs.items() if kind(k) == "obstacle"}

    locked = [k for k, d in doors.items() if d.get("locked")]
    door_keys = {d.get("key") for d in doors.values() if d.get("locked") and d.get("key")}
    weights = sorted((v.get("weight", 0) for v in items.values()), reverse=True)
    max_w = max((v.get("width", 0) for v in items.values()), default=0)
    min_door = min((d.get("width", 9) for d in doors.values()), default=9)
    drawer_w = min((d.get("width", 9) for d in drawers.values()), default=9)

    return {
        "잠긴문": len(locked),
        # wrong_key 가능: 잠긴 문이 있을 때만 의미 있음 (잠긴 문이 없으면 열쇠를 쓸 일이 없음)
        "미끼열쇠": len([k for k in keys if k not in door_keys]) if locked else 0,
        "서랍안물건": sum(1 for v in items.values() if v.get("in")),       # container_closed 가능
        "장애물gap0": sum(1 for o in obstacles.values() if o.get("gap", 0) == 0),   # path_blocked
        "장애물틈": sum(1 for o in obstacles.values() if o.get("gap", 0) > 0),      # too_big(틈)
        "좁은문": int(max_w > min_door),                                    # too_big(문)
        "서랍보다큰물건": int(max_w > drawer_w),                             # too_big(서랍)
        "무게초과조합": int(len(weights) >= 2 and weights[0] + weights[1] > carry),  # too_heavy
        "단일물건초과": int(bool(weights) and weights[0] > carry),
        "물건3개이상": int(len(items) >= 3),                                 # hand_full
        "시작시들고있음": len(agent.get("holding", [])),
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--levels", nargs="+", type=int, default=[1, 2, 3])
    args = ap.parse_args()

    cols = None
    total = {}
    for lv in args.levels:
        files = sorted((TASK_DIR / f"L{lv}").glob("*.json"))
        if not files:
            print(f"L{lv}: 과제 없음 ({TASK_DIR / f'L{lv}'})")
            continue
        level_sum = Counter()
        print(f"\n===== L{lv} ({len(files)}개) =====")
        for f in files:
            data = json.loads(f.read_text(encoding="utf-8"))
            task = data.get("task", data)
            r = inspect(task)
            if cols is None:
                cols = list(r)
                print(f"{'과제':16s} {'템플릿':14s} " + " ".join(f"{c}" for c in cols))
            print(f"{f.stem:16s} {task.get('template', '?'):14s} "
                  + " ".join(f"{str(r[c]):>{len(c)}s}" for c in cols))
            level_sum.update({c: int(r[c] > 0) for c in cols})
        total[lv] = (len(files), level_sum)

    print("\n===== 요약: 해당 상황이 들어 있는 과제 수 =====")
    for lv, (n, s) in total.items():
        print(f"L{lv} ({n}개): " + ", ".join(f"{c} {s[c]}" for c in cols))
    print("\n참고: 0이면 그 실패(괄호 안 코드)는 과제 구성상 나올 수 없음")
    print("  미끼열쇠→wrong_key / 서랍안물건→container_closed / 장애물gap0→path_blocked")
    print("  장애물틈·좁은문·서랍보다큰물건→too_big / 무게초과조합→too_heavy / 물건3개이상→hand_full")


if __name__ == "__main__":
    main()
