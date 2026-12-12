# Unity 물리 시뮬레이터로 LLM 판정 검증하기

LLM이 "이 행동은 성공할까?"를 판정할 때, 그 판정을 DPO 학습 라벨로 써도 되는지 확인하는 연구의 Unity 환경과 실험 파이프라인입니다.
같은 행동을 Unity 물리 시뮬레이터(정답)와 LLM 4개 모델에 판정시켜 비교했습니다.

> 이화여대 인공지능학과 졸업 연구 (4인 팀, 2026.09 ~ 2026.12)
> 이 레포에는 제가 맡은 Unity 환경, 파이프라인 통합, 검증 도구만 담았습니다.
> 한국지능시스템학회 논문지 투고 (심사 중)

![에이전트 데모](docs/demo.gif)

LLM 에이전트가 지시문을 받아 행동하면 Unity가 성공과 실패를 판정합니다. 실패하면 이유(예: too_big, 문보다 물체가 큼)가 표시되고, 실패한 행동과 올바른 행동이 DPO 쌍으로 자동 생성됩니다.

![물리 과제](docs/physics_tasks.jpg)

물리 예측 과제: 도미노, 쌓기, 굴리기. 같은 장면을 시뮬레이터로 돌린 결과를 정답으로 삼아 LLM의 예측과 비교합니다.

## 제가 맡은 부분

| 영역 | 한 일 |
|---|---|
| 설계 | 환경 규칙을 정한 형식 문서 v1 ~ v3 작성, 파트별 작업 요청서 작성 |
| Unity 환경 | EnvManager, 행동 판정 규칙(Open, PickUp, Unlock, Put, Done), 이동과 구역 판정(path_blocked), 크기 판정(too_big), 맵 템플릿 |
| 물리 과제 | 쌓기, 굴리기, 도미노 장면 생성기(±1cm 흔들림 필터), 쌓기 상자 3/5/7개 단계, 물리 과제 화면, 검수용 장면 재생 도구 |
| 통합 | 파트 코드를 로컬 파이프라인 하나로 통합(반복 감지, 환경 불일치 감지, 반복 실행), Python과 Unity를 TCP+JSON으로 연결, Mock 서버 |
| 검증 | Unity와 Mock 일치 검사 도구, 과제 점검 도구, 쌓기 결과와 무게중심 공식 대조, LLM 사전 점검 |
| 실험 운영 | 여러 회사 모델로 다시 판정하는 스크립트, 검수표 생성과 채점, 재현성 검사와 화면 검수 |

## 구조

```
Python (pipeline/)                          Unity (unity/)
 main.py  ── 탐색 에이전트 실행               EnvServer.cs  ── TCP 서버 (포트 5055)
 unity_env.py ── TCP 클라이언트  ◀── JSON ──▶  EnvManager.cs ── 판정과 상태 변경
 mock_server.py ── Unity 없이 테스트           PhysicsSampleGenerator.cs ── 물리 장면 생성
 compare_envs.py ── Unity와 Mock 일치 검사     PhysicsSampleReplay.cs ── 검수용 재생
 rejudge.py ── 여러 LLM으로 재판정
```

메시지는 한 줄에 JSON 하나이고, 요청 하나에 응답 하나를 돌려줍니다.

```json
{"type": "step", "action": "MoveTo", "target": "table_1", "count_step": true}
{"type": "validate", "actions": [{"action": "PickUp", "target": "key_1"}]}
```

| 폴더 | 내용 |
|---|---|
| `unity/Assets` | C# 스크립트, 씬, 프리팹 (Unity 6000.3) |
| `unity/Python` | Unity 동작 테스트 (공통 테스트, 손 과제, 템플릿 전환, 반복 실행) |
| `pipeline` | 탐색 실행, 통신, 일치 검사, 재판정, 과제 점검 스크립트 |
| `pipeline/physics` | 쌓기 장면의 무게중심 공식 계산 (엔진 결과와 비교용) |
| `pipeline/review` | 엔진 판정 검수표 생성과 채점 |
| `templates` | 방 3개짜리 맵 템플릿 1~6 (JSON) |

## 연구 결과

- 4개 모델(Claude Sonnet 5.5, Gemini 3.1 Pro, GPT 5.6 Terra, Gemini 3.1 Flash-Lite)이 1,627문항을 3회씩 판정하고 다수결로 시뮬레이터 결과와 비교
- 규칙 과제와 쌓기 과제는 일부 모델이 96.3~99.0% 일치해 LLM 판정으로 대체 가능
- 충돌 과제(굴리기, 도미노)는 네 모델 모두 73.4% 이하이고, 잘못된 학습 쌍이 38% 이상 생김
- 결론: 규칙이나 멈춘 상태의 계산으로 답이 정해지는 과제는 LLM 판정을 쓸 수 있지만, 물체가 부딪히며 움직이는 과제는 시뮬레이터가 필요함

## 환경과 정답 검증

- Unity와 Mock 일치: 과제 60개 기준 불일치 8건 → 2건 → 0건
- 통신 속도: 100회 연속 실행에서 메시지당 1~2ms
- 물리 장면: ±1cm 흔들어도 결과가 같은 장면만 사용해 696개 중 605개 채택, 재현성 605/605
- 시뮬레이터 정답 검증: 쌓기 장면이 무게중심 공식과 298/301 일치, 화면 검수에서 시뮬레이터 오류 0건
- 비용: 판정 노력을 high 대신 low로 설정해 API 비용을 1/12로 줄임

## 문제를 해결한 사례

- NavMesh 에이전트 반지름 때문에 0.5m 틈을 막힌 길로 판정하던 문제를 찾아, 실제 틈 폭을 재는 방식으로 변경
- 최대 step에 도달해 끝난 에피소드가 성공으로 기록되던 버그, 로그 파일이 서로 덮어써지던 버그 수정
- 작은 모델이 같은 행동을 반복하고 Done을 고르지 않는 문제를 반복 감지와 stuck 종료로 해결
- 파일럿 전에 연결 테스트를 작게 끝까지 돌려, 표본 옵션이 의도와 다르게 동작하는 문제를 미리 발견

## 실행

Unity 없이 통신 경로 확인:

```bash
pip install -r pipeline/requirements.txt
python pipeline/mock_server.py          # 터미널 1
python pipeline/compare_envs.py --limit 2   # 터미널 2
```

Unity로 실행할 때는 `unity/` 폴더를 Unity Hub로 열고 SampleScene에서 Play를 누른 뒤 같은 스크립트를 실행합니다.

API 키는 `pipeline/.env`에 `GEMINI_API_KEY`, `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`로 넣습니다. `.env`는 커밋하지 않습니다.

팀원이 맡은 Mock v3, 오라클, 과제 생성기, LLM 클라이언트는 이 레포에 포함하지 않았습니다. 그래서 `main.py`와 `rejudge.py`는 이 레포만으로는 끝까지 실행되지 않습니다.
