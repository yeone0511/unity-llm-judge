# -*- coding: utf-8 -*-
"""stuck 종료가 작동하는지 확인 (API·Unity 없이 Mock으로)

10/17 파일럿 L2_024에서 실제로 나온 순환을 그대로 흉내 내는 가짜 에이전트 2개로 돌려본다.
  1) 같은 실패 반복: room_B로 가서 막힌 table_2로 이동 시도 → 오라클이 되돌림 → 또 room_B …
     기대: "stuck: 같은 상태에서 MoveTo(table_2) 실패 3번"
  2) 성공하며 맴돌기: 실패 없이 같은 두 곳을 왔다 갔다
     기대: "stuck: 반복 개입 3번 후에도 반복"

실행:
    python test_stuck.py                      # 기본: L2 24번 과제
    python test_stuck.py --task Task_L2_021.json
로그는 LLM_logs/ 에 test_stuck_* 이름으로 남음 (확인 후 지워도 됨)
"""

import argparse

import main


def _out(action, candidates):
    return {"action": action, "choice_idx": candidates.index(action) + 1, "raw_response": "",
            "mismatch": False, "retries": 0, "tokens": 0, "prompt": "[test_stuck]"}


class SameFailAgent:
    """파일럿 L2 순환 재현: 갈 수 있으면 table_2, 아니면 room_B로"""
    def get_action(self, observation, history, candidates):
        for want in ("MoveTo(table_2)", "MoveTo(room_B)"):
            if want in candidates:
                return _out(want, candidates)
        return _out(sorted(c for c in candidates if c != "Done()")[0], candidates)


class WanderAgent:
    """실패 없이 맴돌기: 이동 선택지 중 알파벳 순 앞의 두 개를 번갈아"""
    def __init__(self):
        self.i = 0

    def get_action(self, observation, history, candidates):
        moves = sorted(c for c in candidates if c.startswith("MoveTo"))
        self.i += 1
        return _out(moves[self.i % 2] if len(moves) >= 2 else candidates[0], candidates)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--task", default="Task_L2_024.json")
    args = ap.parse_args()

    level = args.task.split("_")[1]
    task, answer = main.load_task_file(main.TASK_DIR / level / args.task)
    templates = main.load_templates()

    results = {}
    for name, agent in (("same_fail", SameFailAgent()), ("wander", WanderAgent())):
        print(f"\n######## 테스트: {name} ########")
        log = main.run_episode(task, answer, templates, agent, episode_id=f"test_stuck_{name}",
                               model_name="dummy", temperature=0.0)
        results[name] = (log["result"], log["total_steps"], log["max_steps"])

    print("\n===== 결과 =====")
    for name, (res, steps, mx) in results.items():
        ok = "✅" if res == "stuck" else "⚠️"
        print(f"{ok} {name:10s} result={res:13s} steps={steps}/{mx}")
    print("둘 다 stuck이고 steps가 max_steps보다 작으면 정상")
    print("(same_fail이 stuck이 아니면: 이 과제 구조에서 room_B/table_2 순환이 안 생긴 것 → --task로 다른 L2 과제 시도)")
