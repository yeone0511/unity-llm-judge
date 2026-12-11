"""
경사로에서 굴린 공이 세워 둔 블록을 넘어뜨리는지 LLM에게 물어보고, Unity 엔진 결과와 비교하는 확인 스크립트.
정식 실험이 아니라, 동적 장면에서 LLM이 실제로 틀리는지 감을 잡기 위한 용도.
장면은 roll_block_test.csv에서 공 출발 위치를 ±1cm 흔들어도 결과가 같았던 설정만 골랐음.
같은 장면을 REPEATS번(기본 3번)씩 물어서 답이 흔들리는지도 확인함. 장면과 프롬프트는 지난번과 같음.

실행 전:
  pip install google-genai
  export GEMINI_API_KEY="여기에_키"
실행:
  python llm_roll_check.py
결과:
  화면에 장면별 답과 모델별 요약 출력 + llm_roll_check_result_x3.csv 저장
  (한 줄씩 바로 저장하므로 중간에 멈춰도 그때까지 결과는 남음. 지난번 결과 파일은 덮어쓰지 않음)
"""

import csv
import os
import time
from collections import Counter

from google import genai

MODELS = [
    "gemini-3.1-pro-preview",   # 강한 모델
    "gemini-3.1-flash-lite",    # 가벼운 모델
]

REPEATS = 3  # 장면마다 같은 질문을 몇 번 할지
OUTPUT = f"llm_roll_check_result_x{REPEATS}.csv"
FIELDS = ["model", "scene", "repeat", "ramp_h", "ball_mass", "block_t", "block_h", "block_mass",
          "engine", "llm", "correct", "note", "reason", "raw"]

# (번호, 경사 높이 m, 공 질량 kg, 블록 두께 m, 블록 높이 m, 블록 질량 kg, 엔진 결과, 특징)
SCENES = [
    (1, 0.30, 2.0, 0.08, 0.15, 0.2, "버팀", "직관과 반대: 가벼운 블록이 버팀 (2번과 짝)"),
    (2, 0.30, 2.0, 0.08, 0.15, 1.0, "넘어짐", "직관과 반대: 무거운 블록이 넘어짐 (1번과 짝)"),
    (3, 0.15, 2.0, 0.08, 0.15, 0.2, "버팀", "직관과 반대 (4번과 짝)"),
    (4, 0.15, 2.0, 0.08, 0.15, 1.0, "넘어짐", "직관과 반대 (3번과 짝)"),
    (5, 0.05, 2.0, 0.08, 0.30, 1.0, "버팀", "경계: 경사 높이만 다름 (6번과 짝)"),
    (6, 0.15, 2.0, 0.08, 0.30, 1.0, "넘어짐", "경계: 경사 높이만 다름 (5번과 짝)"),
    (7, 0.30, 0.1, 0.03, 0.15, 1.0, "버팀", "경계: 공 질량만 다름 (8번과 짝)"),
    (8, 0.30, 0.5, 0.03, 0.15, 1.0, "넘어짐", "경계: 공 질량만 다름 (7번과 짝)"),
    (9, 0.30, 0.1, 0.03, 0.30, 0.2, "넘어짐", "경계: 블록 두께만 다름 (10번과 짝)"),
    (10, 0.30, 0.1, 0.08, 0.30, 0.2, "버팀", "경계: 블록 두께만 다름 (9번과 짝)"),
    (11, 0.30, 2.0, 0.03, 0.30, 0.2, "넘어짐", "쉬움"),
    (12, 0.05, 0.1, 0.08, 0.15, 1.0, "버팀", "쉬움"),
]


def make_prompt(ramp_h, ball_m, block_t, block_h, block_m) -> str:
    # 판단 규칙(에너지, 토크 등)은 넣지 않음. 장면의 속성과 배치만 제공.
    return f"""평평한 바닥 위에 다음과 같은 장면이 있습니다.
- 경사로: 경사면 길이 0.60m, 낮은 쪽 끝은 바닥 높이(0m)에 닿아 있고 높은 쪽 끝의 높이는 {ramp_h:.2f}m. 고정되어 움직이지 않음.
- 공: 반지름 0.05m의 속이 꽉 찬 구, 질량 {ball_m:.1f}kg. 경사면 위, 높은 쪽 끝에서 경사면을 따라 0.05m 내려온 지점에 정지 상태로 놓여 있음.
- 블록: 직육면체 하나가 바닥에 세워져 있음. 공이 굴러오는 방향의 두께 {block_t:.2f}m, 높이 {block_h:.2f}m, 폭 0.10m, 질량 {block_m:.1f}kg.
  블록의 앞면은 경사로의 낮은 쪽 끝에서 0.30m 떨어져 있고, 공은 굴러 내려온 뒤 바닥을 따라 굴러가 블록 앞면 정중앙(폭 방향)에 정면으로 부딪힘.
- 모든 물체 사이의 마찰계수는 0.6, 반발계수는 0(튀지 않음). 공기저항 없음. 중력가속도 9.8m/s².

공을 놓으면, 공이 부딪힌 뒤 블록은 결국 옆으로 넘어질까요, 서 있는 채로 남을까요?
첫 줄에는 '넘어짐' 또는 '버팀'만 쓰고, 둘째 줄에 이유를 한 줄로 쓰세요."""


def parse_answer(text: str) -> str:
    first_line = text.strip().splitlines()[0] if text.strip() else ""
    if "넘어짐" in first_line:
        return "넘어짐"
    if "버팀" in first_line:
        return "버팀"
    return "판독불가"


def majority(answers):
    # 판독불가는 빼고 다수결. 표가 같으면 '동률'
    counts = Counter(a for a in answers if a in ("넘어짐", "버팀")).most_common()
    if not counts:
        return "판독불가"
    if len(counts) > 1 and counts[0][1] == counts[1][1]:
        return "동률"
    return counts[0][0]


def main():
    client = genai.Client(api_key=os.environ["GEMINI_API_KEY"])
    summary = []

    with open(OUTPUT, "w", encoding="utf-8-sig", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=FIELDS)
        writer.writeheader()

        for model in MODELS:
            print(f"\n=== {model} ===")
            repeat_correct = [0] * REPEATS
            majority_correct = 0
            changed = 0
            for num, ramp_h, ball_m, block_t, block_h, block_m, engine, note in SCENES:
                prompt = make_prompt(ramp_h, ball_m, block_t, block_h, block_m)
                answers = []
                for rep in range(REPEATS):
                    try:
                        resp = client.models.generate_content(model=model, contents=prompt)
                        text = resp.text or ""
                    except Exception as e:
                        text = f"ERROR: {e}"
                    answer = parse_answer(text)
                    answers.append(answer)
                    if answer == engine:
                        repeat_correct[rep] += 1
                    writer.writerow({
                        "model": model, "scene": num, "repeat": rep + 1,
                        "ramp_h": ramp_h, "ball_mass": ball_m,
                        "block_t": block_t, "block_h": block_h, "block_mass": block_m,
                        "engine": engine, "llm": answer, "correct": int(answer == engine),
                        "note": note, "reason": " ".join(text.strip().splitlines()[1:])[:200],
                        "raw": text.strip()[:500],
                    })
                    f.flush()
                    time.sleep(1)  # 호출 간격
                maj = majority(answers)
                majority_correct += maj == engine
                consistent = len(set(answers)) == 1
                changed += not consistent
                print(f"{num:>2}. 엔진 {engine} | 답 {', '.join(answers)} | 다수결 {maj} {'O' if maj == engine else 'X'}"
                      f"{'' if consistent else ' | 답이 바뀜'} ({note})")
            line = (f"{model}: 반복별 정답 {', '.join(str(c) for c in repeat_correct)} (각 {len(SCENES)}개 중)"
                    f" | 다수결 정답 {majority_correct}/{len(SCENES)} | 답이 바뀐 장면 {changed}개")
            print("→ " + line)
            summary.append(line)

    print("\n=== 요약 ===")
    for line in summary:
        print(line)
    print(f"\n저장: {OUTPUT}")


if __name__ == "__main__":
    main()
