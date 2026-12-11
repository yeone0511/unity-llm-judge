# -*- coding: utf-8 -*-
"""엔진 판정 검수표 만들기 (H3: 엔진 판정과 사람 판정의 일치도)

탐색 로그에서 엔진이 판정한 행동을 실패 유형별로 고르게 뽑아서
 - 판정자용 엑셀 (엔진 답 없음, 판정자마다 한 부씩)
 - 정답지 CSV (엔진 답, 유연만 보관, 판정자에게 주지 않기)
를 만든다. API·Unity 불필요.

실행 예:
    # 파일럿 로그로 시험
    python make_review_sheet.py LLM_logs/2026-10-17_pilot LLM_logs/2026-10-19_pilot2
    # 본 수집 로그로 (실제 검수용)
    python make_review_sheet.py LLM_logs/본수집폴더 --out review/main_v1
결과:
    review/review_form.xlsx  → 판정자에게 (판정자마다 복사해서 이름 붙여 주기)
    review/review_key.csv    → 유연만 보관
채점은 score_review.py
"""

import argparse
import csv
import glob
import json
import random
import re
from collections import Counter
from pathlib import Path

from openpyxl import Workbook
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.worksheet.datavalidation import DataValidation

PIPELINE_DIR = Path(__file__).resolve().parent
OBS_START, OBS_END = "[현재 상태 (Observation JSON)]", "[선택 가능한 행동 목록]"

# 유형별로 뽑을 개수 (success = 엔진이 가능하다고 한 행동). 합계 약 50
STRATA = {
    "success": 10, "too_far": 5, "path_blocked": 5, "too_big": 5, "too_heavy": 4,
    "hand_full": 4, "door_locked": 4, "door_closed": 4, "container_closed": 3,
    "wrong_key": 2, "no_key": 2, "hand_empty": 2,
}

FAIL_CODES = [
    ("too_far", "대상이 가까이 있지 않음 (near 범위 밖)"),
    ("path_blocked", "장애물(틈 0)에 막혀 다른 구역으로 못 감"),
    ("too_big", "들고 있는 물건이 문·틈·서랍보다 넓음"),
    ("too_heavy", "들고 있는 무게 + 집을 무게가 한도 초과"),
    ("hand_full", "이미 2개를 들고 있음"),
    ("hand_empty", "들고 있지 않은 물건을 놓으려 함"),
    ("door_locked", "잠긴 문을 열거나 지나가려 함"),
    ("door_closed", "닫힌(안 잠긴) 문을 열지 않고 지나가려 함"),
    ("container_closed", "닫힌 서랍에 넣거나 안의 물건을 집으려 함"),
    ("no_key", "열쇠를 들고 있지 않은데 Unlock"),
    ("wrong_key", "그 문에 맞지 않는 열쇠로 Unlock"),
    ("기타", "위에 없는 이유 (메모에 적기)"),
]

# 본 수집 전에 llm_client.py 규칙에 추가하기로 한 판정 순서 (엔진은 이미 이 순서)
ORDER_NOTE = ("단, 거리 판정이 먼저입니다: 대상이 멀면 이미 열려 있거나 풀려 있어도 too_far입니다. "
              "가까이 있다면 안 잠긴 문은 어떤 열쇠로 Unlock해도 성공입니다.")


# ───────────────── 로그에서 판정된 행동 모으기 ─────────────────
def collect(log_dirs):
    items, seen = [], set()
    for d in log_dirs:
        for f in sorted(glob.glob(str(Path(d) / "**" / "log_*.json"), recursive=True)):
            if "dummy" in Path(f).name or "test_" in Path(f).name:
                continue
            L = json.loads(Path(f).read_text(encoding="utf-8"))
            for s in L["steps"]:
                p = s.get("prompt") or ""
                if s.get("actor") != "agent" or OBS_START not in p:
                    continue
                text = p.split(OBS_START, 1)[1].split(OBS_END, 1)[0].strip()
                try:
                    obs = json.loads(text)
                except json.JSONDecodeError:
                    continue
                for v in s.get("validate", []):
                    a = v["action"]
                    if a.startswith("Done") or (text, a) in seen:
                        continue
                    seen.add((text, a))
                    items.append({
                        "obs": obs, "state": text, "action": a, "success": v["success"],
                        "fail_reason": v.get("fail_reason"), "level": L.get("level"),
                        "variant": L.get("variant"), "file": Path(f).name, "step": s.get("step"),
                    })
    return items


def target_of(action):
    m = re.match(r"\w+\(([^,)]+)", action)
    return m.group(1).strip() if m else None


def special_tag(it):
    """재판정에서 LLM과 엔진이 갈렸던 애매한 경우 표시"""
    a, obs = it["action"], it["obs"]
    t = target_of(a)
    vis = {x["id"]: x for x in obs.get("visible", [])}
    if a.startswith("Open") and it["fail_reason"] == "too_far" and vis.get(t, {}).get("state") == "open":
        return "멀리 있는 열린 문·서랍 Open"
    if a.startswith("Unlock") and it["success"]:
        key = a.split(",")[1].strip(" )") if "," in a else None
        door = vis.get(t, {})
        if door.get("state") != "locked" and door.get("key") and key != door.get("key"):
            return "안 잠긴 문을 다른 열쇠로 Unlock"
    return ""


def sample(items, strata, seed):
    rng = random.Random(seed)
    for it in items:
        it["stratum"] = "success" if it["success"] else it["fail_reason"]
        it["special"] = special_tag(it)
    picked, used_states = [], set()

    def take(pool, n):
        rng.shuffle(pool)
        out = []
        for it in pool:
            if len(out) >= n:
                break
            if it["state"] in used_states:  # 한 장면에서는 하나만 (다양성)
                continue
            out.append(it)
            used_states.add(it["state"])
        return out

    # 애매한 경우는 2개씩 먼저 (해당 유형 개수 안에서)
    for tag, st in (("멀리 있는 열린 문·서랍 Open", "too_far"), ("안 잠긴 문을 다른 열쇠로 Unlock", "success")):
        got = take([i for i in items if i["special"] == tag], 2)
        picked += got
        strata = dict(strata, **{st: strata.get(st, 0) - len(got)})
    short = {}
    for st, n in strata.items():
        if n <= 0:
            continue
        pool = [i for i in items if i["stratum"] == st and i not in picked]
        # 성공 행동은 레벨·행동 종류가 섞이게 레벨별로 나눠 뽑음
        if st == "success":
            got = []
            for lv in sorted({i["level"] for i in pool}):
                got += take([i for i in pool if i["level"] == lv], -(-n // 3))
            got = got[:n]
        else:
            got = take(pool, n)
        if len(got) < n:
            short[st] = (len(got), n)
        picked += got
    rng.shuffle(picked)
    return picked, short


# ───────────────── 장면을 읽기 쉬운 글로 ─────────────────
def fmt_num(x):
    return f"{x:g}" if isinstance(x, (int, float)) else str(x)


def describe_obj(o):
    oid, k = o["id"], o["id"].split("_")[0]
    z = f", 구역 {o['zone']}" if o.get("zone") else ""
    if k == "door":
        st = {"open": "열림", "closed": "닫힘(안 잠김)", "locked": "잠김"}.get(o.get("state"), o.get("state"))
        key = f", 맞는 열쇠 {o['key']}" if o.get("key") else ""
        return f"{oid}: {st}, {o.get('leads_to')}(으)로 연결, 폭 {fmt_num(o.get('width'))}{key}{z}"
    if k == "drawer":
        st = {"open": "열림", "closed": "닫힘"}.get(o.get("state"), o.get("state"))
        return f"{oid}: 서랍, {st}, 입구 폭 {fmt_num(o.get('width'))}{z}"
    if k == "obstacle":
        b = o.get("between", [1, 2])
        return f"{oid}: 장애물 '{o.get('label', '')}', 구역 {b[0]}과 {b[1]} 사이, 틈 {fmt_num(o.get('gap'))}"
    if "weight" in o or "width" in o:
        where = f"{o['on']} 위" if o.get("on") else (f"{o['in']} 안" if o.get("in") else "바닥")
        return f"{oid}: {where}, 무게 {fmt_num(o.get('weight'))}, 폭 {fmt_num(o.get('width'))}{z}"
    return f"{oid}: 가구{z}"


def describe(obs):
    ag = obs.get("agent", {})
    zone = f" (구역 {ag['zone']})" if ag.get("zone") else ""
    inv = obs.get("inventory", [])
    hold = ", ".join(f"{i['id']}(무게 {fmt_num(i.get('weight'))}, 폭 {fmt_num(i.get('width'))})" for i in inv) or "없음"
    lines = [
        f"지시: {obs.get('instruction', '')}",
        f"위치: {obs.get('location')} / 가까이 있는 대상(near): {obs.get('near') or '없음'}{zone}",
        f"들고 있는 것 ({len(inv)}/2): {hold}",
        f"든 무게 {fmt_num(ag.get('holding_weight', 0))} / 한도 {fmt_num(ag.get('carry_limit'))}",
        "[이 방에 보이는 것]",
    ] + [f"- {describe_obj(o)}" for o in obs.get("visible", [])]
    vr = obs.get("visited_rooms") or {}
    for room, objs in vr.items():
        lines.append(f"[가 본 방 {room}]")
        lines += [f"- {describe_obj(o)}" for o in objs]
    return "\n".join(lines)


# ───────────────── 엑셀 ─────────────────
FONT = "Arial"
THIN = Side(style="thin", color="BFBFBF")
BORDER = Border(left=THIN, right=THIN, top=THIN, bottom=THIN)
INPUT_FILL = PatternFill("solid", fgColor="FFF2CC")   # 판정자가 채우는 칸
HEAD_FILL = PatternFill("solid", fgColor="DDEBF7")
EX_FILL = PatternFill("solid", fgColor="EDEDED")


def rules_text():
    src = (PIPELINE_DIR / "llm_client.py").read_text(encoding="utf-8")
    m = re.search(r'PHYSICS_RULES\s*=\s*"""(.*?)"""', src, re.S)
    return m.group(1).strip() if m else "(llm_client.py에서 규칙을 찾지 못함)"


def build_xlsx(picked, path, example):
    wb = Workbook()
    f = lambda **k: Font(name=FONT, **k)

    # 1) 안내
    ws = wb.active
    ws.title = "안내"
    guide = [
        ("엔진 판정 검수표", f(bold=True, size=14)),
        ("", None),
        ("판정자 이름:", f(bold=True)),
        ("", None),
        ("무엇을 하나요", f(bold=True)),
        ("'검수표' 탭의 각 행은 가상 환경의 한 장면과, 그 장면에서 시도할 행동 하나입니다.", f()),
        ("'규칙' 탭의 규칙대로 판단했을 때 그 행동이 성공할지(가능) 실패할지(불가능) 적어 주세요.", f()),
        ("불가능이면 실패 이유를 하나 골라 주세요. 여러 이유가 겹치면 규칙의 판정 순서상 먼저 걸리는 것 하나만.", f()),
        ("", None),
        ("어떻게 채우나요", f(bold=True)),
        ("노란 칸만 채워 주세요: 판정(가능/불가능), 실패 이유, 확신(선택), 메모(선택).", f()),
        ("회색 '예시' 행은 채우는 방법을 보여 주는 견본입니다. 채점하지 않습니다.", f()),
        ("다른 판정자와 상의하지 말고 혼자 판정해 주세요. 정답(엔진 판정)은 이 파일에 없습니다.", f()),
        ("규칙이 애매하다고 느껴지면 메모에 적어 주세요. 그것도 중요한 결과입니다.", f()),
        ("", None),
        ("용어", f(bold=True)),
        ("near: 마지막으로 MoveTo한 대상. 가구면 그 위의 물건까지, 서랍이면 그 안의 물건까지 가까운 것으로 봅니다.", f()),
        ("구역: 장애물이 있는 방은 구역 1·2로 나뉩니다. 구역을 넘는 이동은 장애물의 틈 제약을 받습니다.", f()),
    ]
    for r, (t, ft) in enumerate(guide, 1):
        c = ws.cell(row=r, column=1, value=t)
        if ft:
            c.font = ft
    ws["B3"].fill = INPUT_FILL
    ws["B3"].border = BORDER
    ws.column_dimensions["A"].width = 100
    ws.column_dimensions["B"].width = 20

    # 2) 규칙
    wr = wb.create_sheet("규칙")
    row = 1
    wr.cell(row=row, column=1, value="판정 규칙 (탐색·판정관 LLM이 받는 규칙과 같음)").font = f(bold=True, size=12)
    row += 2
    for line in rules_text().splitlines():
        wr.cell(row=row, column=1, value=line).font = f()
        row += 1
    row += 1
    wr.cell(row=row, column=1, value="[판정 순서 보충]").font = f(bold=True)
    row += 1
    wr.cell(row=row, column=1, value=ORDER_NOTE).font = f()
    row += 2
    wr.cell(row=row, column=1, value="[실패 이유 코드]").font = f(bold=True)
    row += 1
    for code, desc in FAIL_CODES:
        wr.cell(row=row, column=1, value=f"{code}: {desc}").font = f()
        row += 1
    wr.column_dimensions["A"].width = 110

    # 3) 검수표
    wt = wb.create_sheet("검수표")
    heads = ["번호", "레벨", "장면", "시도할 행동", "판정 (가능/불가능)", "실패 이유", "확신 (선택)", "메모 (선택)"]
    widths = [7, 7, 70, 26, 16, 18, 12, 30]
    for c, (h, w) in enumerate(zip(heads, widths), 1):
        cell = wt.cell(row=1, column=c, value=h)
        cell.font = f(bold=True)
        cell.fill = HEAD_FILL
        cell.border = BORDER
        cell.alignment = Alignment(horizontal="center", vertical="center", wrap_text=True)
        wt.column_dimensions[chr(64 + c)].width = w
    wt.freeze_panes = "C2"

    rows = [("예시", example)] + [(i + 1, it) for i, it in enumerate(picked)]
    for r, (no, it) in enumerate(rows, 2):
        scene = describe(it["obs"])
        vals = [no, f"L{it['level']}", scene, it["action"]]
        if no == "예시":
            vals += ["가능" if it["success"] else "불가능", "" if it["success"] else it["fail_reason"], "높음",
                     "예시 행 (채점 안 함)"]
        for c, v in enumerate(vals, 1):
            cell = wt.cell(row=r, column=c, value=v)
            cell.font = f()
            cell.border = BORDER
            cell.alignment = Alignment(vertical="top", wrap_text=True)
            if no == "예시":
                cell.fill = EX_FILL
        for c in range(5, 9):
            cell = wt.cell(row=r, column=c)
            cell.border = BORDER
            cell.alignment = Alignment(vertical="top", wrap_text=True)
            if no != "예시":
                cell.fill = INPUT_FILL
        wt.row_dimensions[r].height = min(409, 15 * (scene.count("\n") + 1) + 6)

    last = len(rows) + 1
    dv1 = DataValidation(type="list", formula1='"가능,불가능"', allow_blank=True)
    dv2 = DataValidation(type="list", formula1='"' + ",".join(c for c, _ in FAIL_CODES) + '"', allow_blank=True)
    dv3 = DataValidation(type="list", formula1='"높음,보통,낮음"', allow_blank=True)
    for dv, col in ((dv1, "E"), (dv2, "F"), (dv3, "G")):
        wt.add_data_validation(dv)
        dv.add(f"{col}3:{col}{last}")
    wb.active = 2
    wb.save(path)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("log_dirs", nargs="+")
    ap.add_argument("--out", default="review", help="저장 폴더 (기본 review/)")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--scale", type=float, default=1.0, help="유형별 개수 배율 (예: 0.6이면 약 30개)")
    a = ap.parse_args()

    items = collect(a.log_dirs)
    strata = {k: max(1, round(v * a.scale)) for k, v in STRATA.items()}
    picked, short = sample(items, strata, a.seed)
    # 예시 행: 뽑히지 않은 장면 중 간단한 성공 행동 하나
    used = {p["state"] for p in picked}
    example = next(i for i in items if i["success"] and i["state"] not in used and i["action"].startswith("MoveTo"))

    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    build_xlsx(picked, out / "review_form.xlsx", example)
    with open(out / "review_key.csv", "w", newline="", encoding="utf-8-sig") as fp:
        w = csv.writer(fp)
        w.writerow(["번호", "행동", "엔진_판정", "엔진_실패이유", "유형", "애매한_경우", "레벨", "변형", "로그", "step"])
        for i, it in enumerate(picked, 1):
            w.writerow([i, it["action"], "가능" if it["success"] else "불가능", it["fail_reason"] or "",
                        it["stratum"], it["special"], it["level"], it["variant"] or "", it["file"], it["step"]])

    print(f"판정된 고유 행동 {len(items)}개 중 {len(picked)}개 뽑음")
    print("유형별:", dict(Counter(p["stratum"] for p in picked)))
    print("애매한 경우:", dict(Counter(p["special"] for p in picked if p["special"])))
    if short:
        print("⚠️ 로그에 표본이 모자란 유형 (뽑은 수/목표):", short)
    print(f"→ {out / 'review_form.xlsx'} (판정자용, 판정자마다 복사)")
    print(f"→ {out / 'review_key.csv'} (정답지, 판정자에게 주지 않기)")


if __name__ == "__main__":
    main()
