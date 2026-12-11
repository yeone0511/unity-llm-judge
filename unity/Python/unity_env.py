"""

[버전 기록]
  unity_env_v1.py (10.04) - 약속 문서 v2 기반 unity와 통신하는 python 연결 클래스

MockUnityEnvironment와 똑같은 reset / step 함수를 가지고 있어서,
나중에 아래 한 줄만 바꾸면 나머지 코드는 그대로 쓸 수 있다.

    env = MockUnityEnvironment()   # 지금
    env = UnityEnvironment()       # Unity 연결 후

※ Unity를 실행하는 컴퓨터에서 '로컬'로 돌려야 한다 (코랩에서는 접속 불가)
※ Unity에서 Play를 누른 상태여야 한다
※ 테스트에는 같은 폴더의 mock_env.py(v2)가 필요하다
"""
import json
import socket


class UnityEnvironment:
    def __init__(self, host="127.0.0.1", port=5055, timeout=10):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.reader = self.sock.makefile("r", encoding="utf-8")

    def _send(self, msg):
        """JSON 한 줄을 보내고, Unity의 응답 한 줄을 받아서 딕셔너리로 반환"""
        line = json.dumps(msg, ensure_ascii=False) + "\n"
        self.sock.sendall(line.encode("utf-8"))
        reply = self.reader.readline()
        if not reply:
            raise ConnectionError("Unity와의 연결이 끊겼습니다")
        return json.loads(reply)

    # ----- mock과 같은 인터페이스 -----
    def reset(self, task):
        return self._send({"type": "reset", "task": task})

    def step(self, msg):
        msg = dict(msg)
        msg.setdefault("type", "step")
        return self._send(msg)

    # ----- 확인용 -----
    def ping(self):
        return self._send({"type": "ping"})

    def debug_objects(self):
        """Unity에 등록된 물건 목록 확인"""
        return self._send({"type": "debug"})

    def close(self):
        self.reader.close()
        self.sock.close()

    def validate(self, actions):
        return  self._send({"type": "validate", "actions": actions})

    def run(self, path):
        """행동 원문 목록을 쭉 실행"""
        from mock_env import parse_action
        for a in path:
            r = self.step(parse_action(a))
            print(f"  {a:28} → {r['success']} {r['fail_reason']}")


# =========================================================
# v2 테스트: mock과 Unity에 같은 행동을 보내 결과 비교
# =========================================================

# Unity 씬의 Inspector 초기값과 똑같아야 한다 (Unity reset은 아직 물건 상태를 세팅하지 않음)
SCENE_TASK = {
    "instruction": "건너편 방의 사과를 가져와",
    "goal": {"holding": "apple_1"},
    "agent": {"room": "room_A"},
    "door_1": {"locked": True, "key": "key_1", "connects": ["room_A", "room_B"]},
    "drawer_1": {"room": "room_A", "open": False},
    "key_1": {"room": "room_A", "on": "table_1"},
    "apple_1": {"room": "room_B", "on": "table_2"},
    "table_1": {"room": "room_A"},
    "table_2": {"room": "room_B"},
}

V2_TEST = [
    "PickUp(key_1)",          # 아무것도 앞에 없음 → too_far
    "MoveTo(room_B)",         # 잠긴 문 → door_locked
    "MoveTo(door_1)",
    "Unlock(door_1, key_1)",  # 열쇠 없음 → no_key
    "MoveTo(table_1)",
    "PickUp(key_1)",          # 탁자 앞이면 그 위 열쇠도 가까움
    "MoveTo(drawer_1)",
    "Put(key_1, drawer_1)",   # 닫힌 서랍 → container_closed
    "Open(drawer_1)",
    "Unlock(door_1, key_1)",  # 서랍 앞에서 문 → too_far
    "MoveTo(door_1)",
    "Unlock(door_1, key_1)",
    "MoveTo(room_B)",         # 잠금만 풀림 → door_closed
    "Open(door_1)",
    "MoveTo(room_B)",         # 문을 지나 room_B, 문 앞에 도착
    "MoveTo(table_2)",
    "PickUp(apple_1)",
    "Done()",
]


def _norm_obs(obs):
    """visible 순서는 환경마다 다를 수 있으므로 id 순으로 정렬해서 비교"""
    obs = dict(obs)
    obs["visible"] = sorted(obs.get("visible", []), key=lambda v: v["id"])
    return obs


def _diff(a, b, path=""):
    """두 딕셔너리의 다른 부분을 짧게 나열"""
    out = []
    for k in sorted(set(a) | set(b)):
        if a.get(k) != b.get(k):
            out.append(f"{path}{k}: mock={a.get(k)} / unity={b.get(k)}")
    return out


def compare_with_mock(env, actions=V2_TEST, task=SCENE_TASK):
    from mock_env import MockUnityEnvironment, parse_action

    mock = MockUnityEnvironment()
    mock.reset(task)
    env.reset(task)

    passed = 0
    for a in actions:
        msg = parse_action(a)
        rm, ru = mock.step(msg), env.step(msg)
        code_m = "OK" if rm["success"] else rm["fail_reason"]
        code_u = "OK" if ru["success"] else ru["fail_reason"]

        problems = []
        if code_m != code_u:
            problems.append(f"판정: mock={code_m} / unity={code_u}")
        problems += _diff(_norm_obs(rm["observation"]), _norm_obs(ru["observation"]), "observation.")
        problems += _diff(rm["full_state"], ru["full_state"], "full_state.")

        ok = not problems
        passed += ok
        print(f"  {'✓' if ok else '✗'} {a:24} mock {code_m:17} unity {code_u:17} near={ru['observation'].get('near')}")
        for p in problems:
            print(f"      ↳ {p}")

    print(f"\n{passed}/{len(actions)} 일치 (판정 + observation + full_state)")


if __name__ == "__main__":
    env = UnityEnvironment()
    print("ping  →", env.ping()["message"])
    print("debug →", env.debug_objects())
    print()
    compare_with_mock(env)
    env.close()
