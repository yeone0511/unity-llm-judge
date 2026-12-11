# -*- coding: utf-8 -*-
"""Unity 연결용 환경 클래스 (Python = 클라이언트, Unity = 서버)

통신 규칙
- TCP, UTF-8 JSON 한 줄(끝에 \\n) = 메시지 1개
- 요청 1개 보내면 응답 1개 받음 (순서대로 하나씩)
- 메시지 형식은 Mock의 handle()과 동일:
    {"type": "reset", "task": {...}}
    {"type": "step", "action": "MoveTo", "target": "table_1", "count_step": true}
    {"type": "validate", "actions": [{"action": ..., "target": ...}, ...]}
    {"type": "ping"}
- 응답 형식도 Mock과 동일 (success, fail_reason, message, done, observation, full_state)
- Unity 쪽 처리 중 에러가 나면 fail_reason = internal_error 등으로 응답 (EnvServer.cs)
- 기본 포트 5055 (EnvServer.cs와 동일)

MockUnityEnvironment와 같은 메서드(reset/step/validate, max_steps)를 가지므로
main.py에서 환경만 바꿔 끼우면 됨.
"""

import json
import socket
import time


# 행동 실패가 아니라 서버/메시지 문제를 뜻하는 fail_reason
SERVER_ERRORS = {"internal_error", "invalid_json", "invalid_message", "invalid_template"}


class UnityConnectionError(RuntimeError):
    pass


class UnityEnvironment:
    def __init__(self, host="127.0.0.1", port=5055, timeout=30.0, connect_retries=5, templates=None):
        # templates는 Mock과 호출 형태를 맞추려고 받기만 함 (템플릿 대조는 Unity 씬이 담당)
        self.host, self.port, self.timeout = host, port, timeout
        self.max_steps = None
        self._sock = None
        self._buf = b""
        self._connect(connect_retries)

    # ---------------- 연결 ----------------
    def _connect(self, retries):
        last = None
        for i in range(retries):
            try:
                self._sock = socket.create_connection((self.host, self.port), timeout=self.timeout)
                self._buf = b""
                return
            except OSError as e:
                last = e
                time.sleep(1 + i)
        raise UnityConnectionError(
            f"Unity 서버({self.host}:{self.port})에 연결하지 못했습니다. "
            f"Unity에서 Play를 눌렀는지, 포트가 맞는지 확인하세요. ({last})")

    def close(self):
        if self._sock:
            try:
                self._sock.close()
            finally:
                self._sock = None

    def __del__(self):
        self.close()

    def _request(self, msg):
        data = (json.dumps(msg, ensure_ascii=False) + "\n").encode("utf-8")
        try:
            self._sock.sendall(data)
            while b"\n" not in self._buf:
                chunk = self._sock.recv(65536)
                if not chunk:
                    raise UnityConnectionError("Unity가 연결을 끊었습니다")
                self._buf += chunk
        except socket.timeout:
            raise UnityConnectionError(f"Unity 응답 시간 초과 ({self.timeout}s): {msg.get('type')}")
        line, self._buf = self._buf.split(b"\n", 1)
        resp = json.loads(line.decode("utf-8"))
        # 서버 쪽 처리 에러는 예외로 (EnvServer는 fail_reason으로, mock_server는 error로 알려줌)
        if isinstance(resp, dict):
            if "error" in resp:
                raise RuntimeError(f"Unity 처리 에러 ({msg.get('type')}): {resp['error']}")
            if resp.get("fail_reason") in SERVER_ERRORS:
                raise RuntimeError(f"Unity 처리 에러 ({msg.get('type')}): "
                                   f"{resp['fail_reason']} - {resp.get('message')}")
        return resp

    # ---------------- Mock과 같은 인터페이스 ----------------
    def ping(self):
        return self._request({"type": "ping"})

    def reset(self, task):
        if isinstance(task, dict) and task.get("type") == "reset":
            task = task.get("task")
        self.max_steps = task.get("max_steps")
        return self._request({"type": "reset", "task": task})

    def step(self, msg, count_step=True):
        out = dict(msg)
        out["type"] = "step"
        out["count_step"] = bool(count_step)
        return self._request(out)

    def validate(self, msg):
        actions = msg.get("actions") if isinstance(msg, dict) else msg
        clean = [{k: a[k] for k in ("action", "target", "tool", "place") if k in a} for a in actions]
        return self._request({"type": "validate", "actions": clean})
