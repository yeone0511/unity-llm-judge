# -*- coding: utf-8 -*-
"""쌓기 샘플마다 무게중심(정적 균형) 계산으로 결정 위치와 경계 거리를 구한다.

사용: python stack_analysis.py 샘플.jsonl  →  샘플_stack_analysis.csv
- static_collapse: 공식으로 본 결과 (어느 접촉면이든 위 상자들의 무게중심이 받침 밖이면 무너짐)
- engine_collapse: 엔진 결과 (is_success의 반대)
- decided_at: 무너진 샘플이 어디서 갈렸는지
    top_only   = 맨 위 상자만 받침 밖 (맨 위만 봐도 맞힐 수 있음)
    top+lower  = 맨 위와 아래 접촉면 모두 받침 밖
    lower_only = 맨 위는 받침 안인데 아래 접촉면에서 받침 밖 (맨 위만 보면 틀림)
- boundary_cm: 경계 거리. 모든 접촉면 중 무게중심이 받침 끝에 가장 가까운 값 (음수면 받침 밖)
- top_margin_cm: 맨 위 접촉면만 봤을 때의 경계 거리
접촉면 번호: -1 = 바닥과 맨 아래 상자, j = j번째 상자와 그 위 상자 (0 = bottom)
"""
import csv, json, sys
from pathlib import Path

def analyze(row):
    objs = row["scene"]["objects"]
    n = len(objs)
    w = [o["size"][0] for o in objs]
    m = [o["mass"] for o in objs]
    x = [o["position"][0] if o["position"] else None for o in objs]
    x[-1] = row["action"]["drop_pos"][0]
    margins = {}
    for j in range(-1, n - 1):
        if j == -1:
            lo, hi, above = -w[0] / 2, w[0] / 2, range(n)
        else:
            lo = max(x[j] - w[j] / 2, x[j + 1] - w[j + 1] / 2)
            hi = min(x[j] + w[j] / 2, x[j + 1] + w[j + 1] / 2)
            above = range(j + 1, n)
        sm = sum(m[i] for i in above)
        com = sum(m[i] * x[i] for i in above) / sm
        margins[j] = min(com - lo, hi - com)
    top = n - 2
    out_of = [j for j, v in margins.items() if v < 0]
    if not out_of:
        decided = ""
    elif out_of == [top]:
        decided = "top_only"
    elif top in out_of:
        decided = "top+lower"
    else:
        decided = "lower_only"
    return n, margins, out_of, decided

def main(path):
    path = Path(path)
    out = path.with_name(path.stem + "_stack_analysis.csv")
    rows = [json.loads(l) for l in path.read_text(encoding="utf-8").splitlines() if l.strip()]
    with open(out, "w", newline="", encoding="utf-8-sig") as f:
        wr = csv.writer(f)
        wr.writerow(["sample_id", "n_boxes", "filter_passed", "engine_collapse", "static_collapse", "agree",
                     "decided_at", "failing_interfaces", "boundary_cm", "top_margin_cm"])
        for r in rows:
            if not r["sample_id"].startswith("st_"):
                continue
            n, margins, out_of, decided = analyze(r)
            eng = not r["engine_result"]["is_success"]
            st = bool(out_of)
            wr.writerow([r["sample_id"], n, r["engine_result"].get("filter_passed"), eng, st, eng == st,
                         decided, " ".join(map(str, out_of)),
                         round(min(margins.values()) * 100, 2), round(margins[n - 2] * 100, 2)])
    print("저장:", out)

if __name__ == "__main__":
    main(sys.argv[1])
