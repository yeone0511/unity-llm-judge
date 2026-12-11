# -*- coding: utf-8 -*-
"""Mock을 Unity 서버처럼 TCP로 띄우는 테스트용 서버

Unity 없이 통신 경로(unity_env.py ↔ 서버)를 검증할 때 사용.
Unity 서버도 이 파일과 똑같이 응답하면 됨 (응답 형식의 기준 구현).

실행:
    python mock_server.py               # 터미널 1
    python main.py --env unity --limit 1 --dummy   # 터미널 2
"""

import argparse
import json
import socket
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "11_mock_oracle"))
from mock_v3 import MockUnityEnvironment  # noqa: E402


def load_templates():
    t = {}
    for p in (ROOT / "10_templates").glob("*.json"):
        t[p.stem] = json.loads(p.read_text(encoding="utf-8"))
    return t


def handle(env, msg):
    kind = msg.get("type")
    if kind == "ping":
        return {"success": True, "message": "pong"}
    if kind == "reset":
        return env.reset(msg["task"])
    if kind == "step":
        count = msg.get("count_step", True)
        action = {k: msg[k] for k in ("action", "target", "tool", "place") if k in msg}
        return env.step(action, count_step=count)
    if kind == "validate":
        return env.validate(msg["actions"])
    return {"error": f"알 수 없는 type: {kind}"}


def serve(host, port):
    env = MockUnityEnvironment(templates=load_templates())
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as srv:
        srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        srv.bind((host, port))
        srv.listen(1)
        print(f"Mock 서버 대기 중: {host}:{port}  (Ctrl+C로 종료)")
        while True:
            conn, addr = srv.accept()
            print("연결됨:", addr)
            with conn, conn.makefile("rwb") as f:
                for line in f:
                    try:
                        resp = handle(env, json.loads(line.decode("utf-8")))
                    except Exception as e:  # 서버는 죽지 않고 에러를 응답
                        resp = {"error": f"{type(e).__name__}: {e}"}
                    f.write((json.dumps(resp, ensure_ascii=False) + "\n").encode("utf-8"))
                    f.flush()
            print("연결 종료:", addr)


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=5055)
    a = ap.parse_args()
    serve(a.host, a.port)
