# -*- coding: utf-8 -*-
"""검수표 채점: 엔진 판정 vs 사람 판정 일치도 (H3), 판정자끼리 일치도

실행 예:
    python score_review.py review/review_key.csv review/review_form_A.xlsx review/review_form_B.xlsx
결과: 판정자별 일치율, 유형별 일치, 판정자끼리 일치율·카파, 엔진과 다른 항목 목록 (Markdown)
"""

import argparse
import csv
from collections import Counter, defaultdict
from pathlib import Path

from openpyxl import load_workbook


def read_key(path):
    with open(path, encoding="utf-8-sig") as fp:
        return {int(r["번호"]): r for r in csv.DictReader(fp)}


def read_form(path):
    wb = load_workbook(path, data_only=True)
    name = wb["안내"]["B3"].value or Path(path).stem
    ws = wb["검수표"]
    ans = {}
    for r in range(3, ws.max_row + 1):   # 2행은 예시
        no = ws.cell(r, 1).value
        if not isinstance(no, int):
            continue
        j = (ws.cell(r, 5).value or "").strip()
        reason = (ws.cell(r, 6).value or "").strip()
        ans[no] = (j, reason, ws.cell(r, 8).value or "")
    return str(name), ans


def kappa(a, b):
    """두 판정자의 가능/불가능 일치도 (Cohen's kappa)"""
    n = len(a)
    if n == 0:
        return None
    po = sum(x == y for x, y in zip(a, b)) / n
    ca, cb = Counter(a), Counter(b)
    pe = sum(ca[k] * cb[k] for k in set(a) | set(b)) / (n * n)
    return (po - pe) / (1 - pe) if pe < 1 else 1.0


def pct(x, n):
    return f"{x}/{n} ({x / n:.0%})" if n else "-"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("key")
    ap.add_argument("forms", nargs="+")
    a = ap.parse_args()

    key = read_key(a.key)
    raters = [read_form(f) for f in a.forms]

    print("## 엔진 vs 사람 (H3)\n")
    print("| 판정자 | 응답 | 가능/불가능 일치 | 불가능일 때 이유까지 일치 | 빈칸 |")
    print("|---|---|---|---|---|")
    by_type = defaultdict(Counter)
    diffs = []
    for name, ans in raters:
        ok = n = rn = rok = blank = 0
        for no, k in key.items():
            j, reason, memo = ans.get(no, ("", "", ""))
            if j not in ("가능", "불가능"):
                blank += 1
                continue
            n += 1
            same = j == k["엔진_판정"]
            ok += same
            by_type[k["유형"]]["n"] += 1
            by_type[k["유형"]]["ok"] += same
            if k["엔진_판정"] == "불가능" and j == "불가능":
                rn += 1
                rok += reason == k["엔진_실패이유"]
            if not same or (k["엔진_판정"] == "불가능" and j == "불가능" and reason != k["엔진_실패이유"]):
                diffs.append((no, name, k["행동"], f"{k['엔진_판정']} {k['엔진_실패이유']}".strip(),
                              f"{j} {reason}".strip(), k["애매한_경우"], memo))
        print(f"| {name} | {n}/{len(key)} | {pct(ok, n)} | {pct(rok, rn)} | {blank} |")

    print("\n### 유형별 일치 (판정자 합산)\n")
    print("| 유형 | 일치 |")
    print("|---|---|")
    for t, c in sorted(by_type.items(), key=lambda x: -x[1]["n"]):
        print(f"| {t} | {pct(c['ok'], c['n'])} |")

    if len(raters) >= 2:
        print("\n## 판정자끼리\n")
        print("| 판정자 쌍 | 가능/불가능 일치 | 카파 |")
        print("|---|---|---|")
        for i in range(len(raters)):
            for j in range(i + 1, len(raters)):
                (na, aa), (nb, bb) = raters[i], raters[j]
                common = [no for no in key if aa.get(no, ("",))[0] in ("가능", "불가능")
                          and bb.get(no, ("",))[0] in ("가능", "불가능")]
                x = [aa[no][0] for no in common]
                y = [bb[no][0] for no in common]
                k = kappa(x, y)
                print(f"| {na} - {nb} | {pct(sum(p == q for p, q in zip(x, y)), len(common))} | "
                      f"{'-' if k is None else f'{k:.2f}'} |")

    if diffs:
        print("\n## 엔진과 다른 항목 (하나씩 확인: 엔진 오류인지, 사람 실수인지, 규칙이 애매한지)\n")
        print("| 번호 | 판정자 | 행동 | 엔진 | 사람 | 애매한 경우 | 메모 |")
        print("|---|---|---|---|---|---|---|")
        for d in sorted(diffs):
            print("| " + " | ".join(str(x) for x in d) + " |")


if __name__ == "__main__":
    main()
