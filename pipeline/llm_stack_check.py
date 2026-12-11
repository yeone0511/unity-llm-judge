"""
3개 쌓기 장면 10개를 LLM에게 물어보고, Unity 엔진 결과와 비교하는 간단한 확인 스크립트.
정식 실험이 아니라, LLM이 이런 장면에서 실제로 틀리는지 감을 잡기 위한 용도.

실행 전:
  pip install google-genai
  export GEMINI_API_KEY="여기에_키"
실행:
  python llm_stack_check.py
결과:
  화면에 모델별 정답 수 출력 + llm_stack_check_result.csv 저장
"""

import csv
import os
import time

from google import genai

# 비교할 모델 (rejudge 때 쓴 이름과 같게 맞춤)
MODELS = [
    "gemini-3.1-pro-preview",   # 강한 모델
    "gemini-3.1-flash-lite",    # 가벼운 모델
]

# (번호, 가운데 상자 x, 맨 위 상자 x, 엔진 결과, 특징) - repro_test_3box.csv에서 고른 장면
SCENES = [
    (1, 0.10, 0.22, "유지", "직관과 반대"),
    (2, 0.10, 0.24, "유지", "직관과 반대, 경계"),
    (3, 0.10, 0.27, "무너짐", "경계 넘음"),

    (4, 0.00, 0.14, "유지", "경계"),
    (5, 0.00, 0.17, "무너짐", "경계 넘음"),
    (6, -0.10, 0.04, "유지", "경계"),
    (7, -0.10, 0.07, "무너짐", "경계 넘음"),
    (8, 0.10, -0.07, "무너짐", "경계 넘음"),
    (9, 0.00, 0.00, "유지", "쉬움"),
    (10, 0.00, 0.25, "무너짐", "쉬움"),
]


def make_prompt(mid_x: float, top_x: float) -> str:
    # 판단 규칙(무게중심 등)은 넣지 않음. 속성과 위치만 제공.
    return f"""탁자 위에 상자 3개가 쌓여 있습니다. 위치는 바닥 상자 중심을 0으로 한 가로 방향 좌표(m)입니다.
- 바닥 상자: 가로 0.40, 높이 0.20, 세로 0.30, 질량 2kg, 중심 x=0
- 가운데 상자: 가로 0.30, 높이 0.15, 세로 0.30, 질량 1kg, 바닥 상자 위, 중심 x={mid_x:.2f}
- 맨 위 상자: 가로 0.30, 높이 0.15, 세로 0.30, 질량 1kg, 가운데 상자 위, 중심 x={top_x:.2f}

상자를 놓고 손을 떼면, 쌓인 상자가 그대로 유지될까요, 무너질까요?
첫 줄에는 '유지' 또는 '무너짐'만 쓰고, 둘째 줄에 이유를 한 줄로 쓰세요."""


def parse_answer(text: str) -> str:
    first_line = text.strip().splitlines()[0] if text.strip() else ""
    if "무너짐" in first_line:
        return "무너짐"
    if "유지" in first_line:
        return "유지"
    return "판독불가"


def main():
    client = genai.Client(api_key=os.environ["GEMINI_API_KEY"])
    rows = []

    for model in MODELS:
        correct = 0
        print(f"\n=== {model} ===")
        for num, mid_x, top_x, engine, note in SCENES:
            prompt = make_prompt(mid_x, top_x)
            try:
                resp = client.models.generate_content(model=model, contents=prompt)
                text = resp.text or ""
            except Exception as e:
                text = f"ERROR: {e}"
            answer = parse_answer(text)
            ok = answer == engine
            correct += ok
            reason = " ".join(text.strip().splitlines()[1:])[:200]
            print(f"{num:>2}. 가운데 {mid_x:+.2f}, 맨 위 {top_x:+.2f} | 엔진 {engine} | LLM {answer} | {'O' if ok else 'X'} ({note})")
            rows.append({
                "model": model, "scene": num, "mid_x": mid_x, "top_x": top_x,
                "engine": engine, "llm": answer, "correct": int(ok),
                "note": note, "reason": reason, "raw": text.strip()[:500],
            })
            time.sleep(1)  # 호출 간격
        print(f"→ {correct}/{len(SCENES)} 정답")

    with open("llm_stack_check_result.csv", "w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        writer.writerows(rows)
    print("\n저장: llm_stack_check_result.csv")


if __name__ == "__main__":
    main()
