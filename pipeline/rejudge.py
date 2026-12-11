# -*- coding: utf-8 -*-
"""탐색 로그 → 고유 상태 재판정 (연구 계획 ③ LLM Re-judgement)

탐색 로그에서 에이전트가 본 상태(observation)를 중복 없이 모으고,
판정 모델에게 그 상태의 모든 선택지를 가능/불가능 + 실패 사유로 판정시킨다.
엔진 판정(validate)은 로그에 있는 것을 그대로 같이 저장 → analyze_judge.py로 비교.

- 판정 프롬프트는 llm_client.LLMEvaluator 것을 그대로 사용 (항상 full 규칙)
- 모델 이름으로 회사 자동 선택: gemini-* / gpt-*, o* / claude-*
  키: .env 의 GEMINI_API_KEY / OPENAI_API_KEY / ANTHROPIC_API_KEY
- 결과: rejudge/rejudge_<모델>_<effort>.jsonl (한 줄 = 모델 1개 × 상태 1개 × 반복 1회, 형식 문서 10-3)

실행 예:
    # 1) API 없이 흐름 확인 (가짜 판정관)
    python rejudge.py LLM_logs/2026-10-14_pilot_lite --dummy --limit 5
    # 2) 실제 모델로 상태 5개만
    python rejudge.py LLM_logs/2026-10-14_pilot_lite --model gemini-3.1-pro --limit 5
    # 몇 건 판정하게 되는지만 확인 (API 호출 없음)
    python rejudge.py LLM_logs/2026-10-17_pilot --model gemini-3.1-pro --sample 120 --dry-run
    # --sample은 물리 제약 등 드문 실패 유형(--priority)이 있는 상태를 먼저 전부 넣고, 나머지를 레벨별로 채움
    # 3) 전체 + 무작위 30개 상태는 3번씩 반복 판정 (일관성 지표)
    python rejudge.py LLM_logs/파일럿폴더1 LLM_logs/파일럿폴더2 --model gemini-3.1-pro --repeats 3 --repeat-states 30
    # 끊겼으면 같은 명령 다시 실행 → 이미 한 (상태, 반복)은 건너뜀
"""

import argparse
import csv
import glob
import hashlib
import json
import os
import random
import re
import sys
import threading
import time
from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
from types import SimpleNamespace

import llm_client

sys.path.insert(0, str(Path(__file__).resolve().parent))
from common import llm_client_common
from common.llm_client_common import DailyQuotaExceeded, LLMEvaluator, PHYSICS_RULES

PIPELINE_DIR = Path(__file__).resolve().parent
OUT_DIR = PIPELINE_DIR / "rejudge"

OBS_START = "[현재 상태 (Observation JSON)]"
OBS_END = "[선택 가능한 행동 목록]"

# 비용 계산용 가격 (USD / 100만 토큰). 키 발급할 때 각 회사 가격표 보고 채우기
# 없으면 비용은 비워두고 토큰만 기록
PRICES = {
    "gemini-3.1-flash-lite": {"input": 2.0, "output": 10.0},
    "gemini-3.1-pro-preview": {"input": 2.0, "output": 12.0},
    "gpt-5.6-terra": {"input": 2.0, "output": 12.0},
    "claude-sonnet-5-5": {"input": 2.0, "output": 10.0},
}
# 모델별 기본 동시 요청 수 / RPM 한도
DEFAULT_RATE_LIMITS = {
    "flash-lite": {"concurrency": 22, "rpm": 600},
    "gemini": {"concurrency": 4, "rpm": 20},
    "openai": {"concurrency": 1, "rpm": 2},
    "claude": {"concurrency": 11, "rpm": 70},
    "dummy": {"concurrency": 8, "rpm": 0},
}
def get_default_limits(model_name, is_dummy=False):
    if is_dummy:
        return DEFAULT_RATE_LIMITS["dummy"]
    name = model_name.lower()
    if "flash-lite" in name:
        return DEFAULT_RATE_LIMITS["flash-lite"]
    if name.startswith("gemini"):
        return DEFAULT_RATE_LIMITS["gemini"]
    if name.startswith(("gpt", "o1", "o3", "o4")):
        return DEFAULT_RATE_LIMITS["openai"]
    if name.startswith("claude"):
        return DEFAULT_RATE_LIMITS["claude"]
    return {"concurrency": 4, "rpm": 60}

# ───────────────── 0. 물리형 분류 및 outcome_changed 헬퍼 ─────────────────
def detect_task_group(scene_or_sample_id, fallback="규칙형"):
    sid = str(scene_or_sample_id or "").lower()
    if sid.startswith("st_"):
        return "계산형"
    if sid.startswith(("dy_", "dm_")):
        return "충돌형"
    return fallback


def compute_outcome_changed(scene_id, is_success):
    """물체가 무너지거나 넘어졌으면 True (쌓기: 실패 시 True, 굴리기·도미노: 성공 시 True, 규칙형: 빈칸)"""
    if is_success is None:
        return ""
    sid = str(scene_id or "").lower()
    if sid.startswith("st_"):
        return not bool(is_success)
    if sid.startswith(("dy_", "dm_")):
        return bool(is_success)
    return ""


def _action_key(act):
    """dict 형태 action도 Counter/집합 키로 쓸 수 있게 정규화"""
    return json.dumps(act, sort_keys=True, ensure_ascii=False) if isinstance(act, dict) else str(act)

# ───────────────── 1. 로그에서 고유 상태 모으기 ─────────────────
def extract_observation(prompt):
    """프롬프트의 [현재 상태 (Observation JSON)] 부분을 dict로"""
    if not prompt or OBS_START not in prompt or OBS_END not in prompt:
        return None
    body = prompt.split(OBS_START, 1)[1].split(OBS_END, 1)[0].strip()
    try:
        return json.loads(body)
    except json.JSONDecodeError:
        return None

def state_id_of(observation):
    key = json.dumps(observation, sort_keys=True, ensure_ascii=False)
    return "s_" + hashlib.sha1(key.encode("utf-8")).hexdigest()[:12]

def _build_obs_index(log_root):
    index = {}
    root = Path(log_root)
    if not root.exists():
        return index
    for f in glob.glob(str(root / "**" / "log_*.json"), recursive=True):
        p = Path(f)
        if "dummy" in p.name:
            continue
        try:
            log = json.loads(p.read_text(encoding="utf-8"))
        except Exception:
            continue
        for st in log.get("steps", []):
            if st.get("actor") != "agent":
                continue
            obs = extract_observation(st.get("prompt", ""))
            if obs is not None:
                index[(p.name, st.get("step"))] = obs
    return index

def collect_states(log_dirs, default_task_group="규칙형", log_root=None):
    """같은 observation은 한 번만 (프롬프트 조건·모델·반복 실행이 달라도 같은 상태면 하나)"""
    states, skipped = {}, {"dummy": 0, "no_obs": 0, "no_validate": 0, "filtered_out": 0}
    files = []
    for d in log_dirs:
        p = Path(d)
        if p.is_file() and p.suffix in {".jsonl", ".json"}:
            files.append(str(p))
        else:
            files += sorted(glob.glob(str(p / "**" / "log_*.json"), recursive=True))

    obs_index = None
    for f in files:
        fp = Path(f)
        # log_*.json(규칙형 탐색 원본)은 아래 (C)에서 처리
        if fp.suffix == ".jsonl" or (fp.suffix == ".json" and not fp.name.startswith("log_")):
            lines = (
                fp.read_text(encoding="utf-8").splitlines()
                if fp.suffix == ".jsonl"
                else [json.dumps(x, ensure_ascii=False) for x in json.loads(fp.read_text(encoding="utf-8"))]
            )
            for line in lines:
                if not line.strip():
                    continue
                row = json.loads(line)
                eng = row.get("engine_result") if isinstance(row.get("engine_result"), dict) else None

                # filter_passed -> True인 줄만 사용
                fp_top = row.get("filter_passed")
                fp_eng = eng.get("filter_passed") if eng else None
                if (fp_top is not None and fp_top is not True) or (fp_eng is not None and fp_eng is not True):
                    skipped["filtered_out"] += 1
                    continue

                # (A) 물리형 JSONL 줄 (scene + action + engine_result.is_success)
                if eng is not None and "scene" in row and "action" in row:
                    if not isinstance(eng.get("is_success"), bool):
                        skipped["no_validate"] += 1
                        continue
                    scene_id = row.get("scene_id", "")
                    sample_id = row.get("sample_id") or row.get("state_id") or state_id_of(
                        {"scene_id": scene_id, "scene": row["scene"], "action": row["action"]}
                    )
                    if sample_id in states:
                        continue
                    t_group = (
                        row.get("task_group")
                        if row.get("task_group") in {"규칙형", "계산형", "충돌형"}
                        else detect_task_group(scene_id or sample_id, default_task_group)
                    )
                    states[sample_id] = {
                        "state_id": sample_id,
                        "sample_id": sample_id,
                        "scene_id": scene_id,
                        "task_group": t_group,
                        "source_log": {"file": fp.name, "scene_id": scene_id, "sample_id": sample_id},
                        "level": row.get("level"),
                        "variant": row.get("variant", "base"),
                        "observation": {"scene_id": scene_id, "scene": row["scene"]},
                        "validate": [{"action": row["action"], "success": eng["is_success"], "fail_reason": None}],
                        "n_occurrences": 1,
                    }
                    continue

                # (B) 기존 규칙형 JSONL 줄
                obs = row.get("observation")
                if obs is None and isinstance(row.get("source_log"), dict):
                    if obs_index is None:
                        obs_index = _build_obs_index(log_root or (PIPELINE_DIR / "LLM_logs"))
                    src = row["source_log"]
                    obs = obs_index.get((src.get("file"), src.get("step")))
                if obs is None:
                    skipped["no_obs"] += 1
                    continue
                if not row.get("validate"):
                    skipped["no_validate"] += 1
                    continue
                sid = row.get("state_id") or state_id_of(obs)
                if sid in states:
                    continue
                t_group = (
                    row.get("task_group")
                    if row.get("task_group") in {"규칙형", "계산형", "충돌형"}
                    else default_task_group
                )
                states[sid] = {
                    "state_id": sid,
                    "sample_id": row.get("sample_id", sid),
                    "scene_id": row.get("scene_id", ""),
                    "task_group": t_group,
                    "source_log": row.get("source_log", {"file": fp.name}),
                    "level": row.get("level"),
                    "variant": row.get("variant", "base"),
                    "observation": obs,
                    "validate": row["validate"],
                    "n_occurrences": row.get("n_occurrences", 1),
                }
            continue

        # (C) 탐색 원본 log_*.json
        if "dummy" in fp.name:
            skipped["dummy"] += 1
            continue
        log = json.loads(fp.read_text(encoding="utf-8"))
        t_group = (
            log.get("task_group")
            if log.get("task_group") in {"규칙형", "계산형", "충돌형"}
            else default_task_group
        )
        for st in log.get("steps", []):
            if st.get("actor") != "agent":
                continue
            obs = extract_observation(st.get("prompt", ""))
            if obs is None:
                skipped["no_obs"] += 1
                continue
            if not st.get("validate"):
                skipped["no_validate"] += 1
                continue
            sid = state_id_of(obs)
            if sid in states:
                states[sid]["n_occurrences"] += 1
                continue
            states[sid] = {
                "state_id": sid,
                "sample_id": sid,
                "scene_id": "",
                "task_group": t_group,
                "source_log": {
                    "episode_id": log.get("episode_id"),
                    "step": st.get("step"),
                    "file": fp.name,
                },
                "level": log.get("level"),
                "variant": log.get("variant", "base"),
                "observation": obs,
                "validate": st["validate"],
                "n_occurrences": 1,
            }
    return list(states.values()), len(files), skipped


# ───────────────── 2-1. 회사별 모델 연결 ─────────────────
# llm_client의 call_llm / LLMEvaluator가 쓰는 형태(generate_content(prompt) → .text, .usage_metadata)로 맞춤
def _usage(inp, out):
    return SimpleNamespace(prompt_token_count=inp, candidates_token_count=out,
                           total_token_count=(inp or 0) + (out or 0))

# 동시 요청 시 분당 요청 수(RPM) 한도 제어
class _RateLimiter:
    def __init__(self, rpm=0, min_interval=0.0):
        self.lock = threading.Lock()
        rpm_interval = (60.0 / rpm) if rpm and rpm > 0 else 0.0
        self.interval = max(min_interval or 0.0, rpm_interval)
        self.next_time = 0.0

    def wait(self):
        if self.interval <= 0:
            return
        with self.lock:
            now = time.monotonic()
            if now < self.next_time:
                delay = self.next_time - now
                self.next_time += self.interval
            else:
                delay = 0.0
                self.next_time = now + self.interval
        if delay > 0:
            time.sleep(delay)

class _OpenAIModel:
    def __init__(self, model_name, temperature, effort=None):
        from openai import OpenAI
        self.client = OpenAI(api_key=os.getenv("OPENAI_API_KEY"))
        self.model_name, self.temperature, self.effort = model_name, temperature, effort
        self.applied_effort = {"reasoning_effort": effort} if effort else {}

    def generate_content(self, prompt):
        kw = dict(model=self.model_name, messages=[{"role": "user", "content": prompt}],
                  response_format={"type": "json_object"})
        if self.effort:
            kw["reasoning_effort"] = self.effort  # 추론(생각) 양: low / medium / high
        try:
            r = self.client.chat.completions.create(temperature=self.temperature, **kw)
        except Exception as e:  # 추론형 모델은 temperature 지정이 안 되는 경우가 있음
            if "temperature" not in str(e):
                raise
            r = self.client.chat.completions.create(**kw)
        u = r.usage
        return SimpleNamespace(text=r.choices[0].message.content,
                               usage_metadata=_usage(u.prompt_tokens, u.completion_tokens))


class _AnthropicModel:
    def __init__(self, model_name, temperature, effort=None):
        import anthropic
        self.client = anthropic.Anthropic(api_key=os.getenv("ANTHROPIC_API_KEY"))
        self.model_name, self.temperature, self.effort = model_name, temperature, effort
        self.applied_effort = {"output_config": {"effort": effort}} if effort else {}

    def generate_content(self, prompt):
        # Claude Sonnet 5.5 등 최신 모델은 temperature를 바꾸면 400 에러 → 지정하지 않음
        # 생각(thinking) 토큰도 max_tokens에 포함되므로 넉넉하게
        kw = dict(model=self.model_name, max_tokens=16000,
                  messages=[{"role": "user", "content": prompt}])
        if self.effort:
            kw["output_config"] = {"effort": self.effort}  # 추론(생각) 양: low / medium / high
        r = self.client.messages.create(**kw)
        text = "".join(b.text for b in r.content if getattr(b, "type", "") == "text")
        return SimpleNamespace(text=text,
                               usage_metadata=_usage(r.usage.input_tokens, r.usage.output_tokens))


class _DummyModel:
    """API 없이 흐름 테스트: 규칙형·물리형 모두 엔진 판정을 85% 확률로 따라감"""
    def __init__(self, states):
        self.rule_lookup = {}
        self.phys_lookup = {}
        for s in states:
            if s.get("scene_id"):
                scene_key = state_id_of({"scene": s["observation"]["scene"]})
                act_key = _action_key(s["validate"][0]["action"])
                self.phys_lookup[(scene_key, act_key)] = (s["scene_id"], bool(s["validate"][0]["success"]))
            else:
                self.rule_lookup[s["state_id"]] = s["validate"]
        self.applied_effort = {"dummy_effort": "low"}

    def generate_content(self, prompt):
        obs = extract_observation(prompt.replace("[판정해야 할 행동 목록]", OBS_END))
        rng = random.Random(hash((state_id_of(obs), time.perf_counter_ns())))

        # 물리형 프롬프트 응답
        if isinstance(obs, dict) and set(obs.keys()) == {"scene"}:
            m = re.search(r"\[판정해야 할 행동 목록\]\s*\n1\.\s*(\{.*\})", prompt)
            act_obj = json.loads(m.group(1))["action"] if m else {}
            scene_id, eng_succ = self.phys_lookup[(state_id_of(obs), _action_key(act_obj))]
            sim_succ = (not eng_succ) if rng.random() < 0.15 else eng_succ
            phys_res = (not sim_succ) if str(scene_id).lower().startswith("st_") else sim_succ
            return SimpleNamespace(
                text=json.dumps({"results": [{"physical_result": phys_res}]}),
                usage_metadata=_usage(0, 0),
            )
        # 규칙형 프롬프트 응답
        res = []
        for v in self.rule_lookup[state_id_of(obs)]:
            r = dict(v)
            if rng.random() < 0.15:
                r = {
                    "action": v["action"],
                    "success": not v["success"],
                    "fail_reason": None if not v["success"] else "too_far",
                }
            res.append(r)
        return SimpleNamespace(text=json.dumps({"results": res}), usage_metadata=_usage(0, 0))
    
class _Recorder:
    """호출마다 응답 시간·입출력 토큰 기록 (재시도까지 합산)"""
    def __init__(self, inner, limiter=None, max_retries=4):
        self.inner = inner
        self.limiter = limiter
        self.max_retries = max_retries
        self._local = threading.local()

    def reset(self):
        self._local.ms = 0.0
        self._local.inp = 0
        self._local.out = 0
        self._local.errors = []
        self._local.api_attempt = 0

    @property
    def errors(self):
        if not hasattr(self._local, "errors"):
            self._local.errors = []
        return self._local.errors

    @property
    def ms(self):
        return getattr(self._local, "ms", 0.0)

    @property
    def inp(self):
        return getattr(self._local, "inp", 0)

    @property
    def out(self):
        return getattr(self._local, "out", 0)

    def generate_content(self, prompt):
        for attempt in range(self.max_retries + 1):
            if self.limiter:
                self.limiter.wait()
            self._local.api_attempt = getattr(self._local, "api_attempt", 0) + 1
            t0 = time.perf_counter()
            try:
                r = self.inner.generate_content(prompt)
            except Exception as e:
                self.errors.append({"attempt": {"api": self._local.api_attempt}, "stage": "api",
                                    "exception_type": type(e).__name__, "message": str(e),
                                    "raw_response": None})
                if isinstance(e, DailyQuotaExceeded):
                    raise
                msg = str(e).lower()
                is_rate = ("429" in msg) or ("rate" in msg and "limit" in msg) or ("resource_exhausted" in msg)
                if is_rate and attempt < self.max_retries:
                    time.sleep((2 ** attempt) + random.uniform(0.1, 0.8))
                    continue
                raise
            self._local.ms = getattr(self._local, "ms", 0.0) + (time.perf_counter() - t0) * 1000
            u = getattr(r, "usage_metadata", None)
            self._local.inp = getattr(self._local, "inp", 0) + (getattr(u, "prompt_token_count", 0) or 0)
            self._local.out = (
                getattr(self._local, "out", 0)
                + (getattr(u, "candidates_token_count", 0) or 0)
                + (getattr(u, "thoughts_token_count", 0) or 0)
            )
            return r

class _GeminiThinkingModel:
    """Gemini 3.x: 생각 수준(thinking_level)을 지정할 수 있게 llm_client 모델을 감쌈"""
    def __init__(self, model_name, temperature, effort=None):
        from google.genai import types
        self.inner = llm_client._make_model(model_name, temperature)
        self.applied_effort = {}
        if effort:
            try:
                tc = types.ThinkingConfig(thinking_level=effort)
                self.applied_effort = {"thinking_level": effort}
            except Exception as e:
                raise RuntimeError("google-genai가 오래돼서 thinking_level을 지원하지 않습니다. "
                                   "python -m pip install -U google-genai 후 다시 실행하세요.") from e
            self.inner.config = types.GenerateContentConfig(
                temperature=temperature, response_mime_type="application/json", thinking_config=tc)

    def generate_content(self, prompt):
        return self.inner.generate_content(prompt)


def make_judge(model_name, dummy_lookup=None, temperature=1.0, effort=None, limiter=None):
    """LLMEvaluator의 프롬프트·파싱은 그대로 쓰고, 모델 객체만 회사에 맞게 교체"""
    judge = LLMEvaluator.__new__(LLMEvaluator)   # __init__(Gemini 전용) 건너뜀
    judge.evaluation_rules = PHYSICS_RULES        # 판정은 항상 full 규칙
    name = model_name.lower()
    if dummy_lookup is not None:
        inner = _DummyModel(dummy_lookup)
    elif name.startswith("gemini"):
        inner = _GeminiThinkingModel(model_name, temperature, effort)
    elif name.startswith(("gpt", "o1", "o3", "o4")):
        inner = _OpenAIModel(model_name, temperature, effort)
    elif name.startswith("claude"):
        inner = _AnthropicModel(model_name, temperature, effort)
    else:
        raise ValueError(f"어느 회사 모델인지 모르겠습니다: {model_name}")
    judge.model = _Recorder(inner, limiter=limiter)
    judge.applied_effort = getattr(inner, "applied_effort", {})
    return judge

# ───────────────── 2-2. 다수결 판정 및 반복 일관성 집계 ─────────────────
def compute_majority_summary(state_info, repeat_rows):
    """한 상태의 k회 반복 결과를 다수결 판정 및 일관성 지표로 집계"""
    rows = sorted([r for r in repeat_rows if r.get("results")], key=lambda r: r.get("repeat", 0))
    k = len(rows)

    votes_by_act = defaultdict(list)
    full_signatures = []
    for r in rows:
        sig = []
        for item in r["results"]:
            akey = _action_key(item.get("action"))
            succ = bool(item.get("success"))
            reason = item.get("fail_reason")
            votes_by_act[akey].append((succ, reason))
            sig.append((akey, succ, reason))
        full_signatures.append(tuple(sorted(sig)))

    majority_results = []
    action_consistencies = []
    for v in state_info["validate"]:
        act = v["action"]
        akey = _action_key(act)
        act_votes = votes_by_act.get(akey, [])
        if not act_votes:
            majority_results.append({"action": act, "success": None, "fail_reason": None, "vote_detail": {}})
            action_consistencies.append(0.0)
            continue

        succ_counts = Counter(s for s, _ in act_votes)
        first_succ = act_votes[0][0]
        win_succ = max([True, False], key=lambda s: (succ_counts[s], s == first_succ))
        win_count = succ_counts[win_succ]
        action_consistencies.append(win_count / len(act_votes))

        if win_succ:
            win_reason = None
        else:
            reason_counts = Counter(r for s, r in act_votes if not s)
            first_reason = next((r for s, r in act_votes if not s), None)
            win_reason = max(reason_counts.keys(), key=lambda r: (reason_counts[r], r == first_reason))

        majority_results.append({
            "action": act,
            "success": win_succ,
            "fail_reason": win_reason,
            "vote_detail": {"true": succ_counts[True], "false": succ_counts[False]},
        })

    consistency_rate = round(sum(action_consistencies) / len(action_consistencies), 4) if action_consistencies else 0.0
    exact_match_rate = round(Counter(full_signatures).most_common(1)[0][1] / k, 4) if full_signatures else 0.0
    is_unanimous = (consistency_rate == 1.0)

    matched = sum(
        1 for v, m in zip(state_info["validate"], majority_results)
        if m["success"] is not None and bool(v["success"]) == bool(m["success"])
    )
    majority_acc = round(matched / len(state_info["validate"]), 4) if state_info["validate"] else 0.0

    scene_id = state_info.get("scene_id", "")
    eng_succ = bool(state_info["validate"][0]["success"]) if scene_id else None
    maj_succ = (
        bool(majority_results[0]["success"])
        if (scene_id and majority_results and majority_results[0]["success"] is not None)
        else None
    )

    tot_inp = sum(r.get("input_tokens", 0) for r in rows)
    tot_out = sum(r.get("output_tokens", 0) for r in rows)
    tot_tok = sum(r.get("tokens", 0) for r in rows)
    costs = [r["cost_usd"] for r in rows if r.get("cost_usd") is not None]
    tot_cost = round(sum(costs), 6) if costs else None
    latencies = [r.get("latency_ms", 0.0) for r in rows]

    out = {
        "state_id": state_info["state_id"],
        "sample_id": state_info.get("sample_id", state_info["state_id"]),
        "scene_id": scene_id,
        "task_group": state_info["task_group"],
        "level": state_info["level"],
        "variant": state_info.get("variant", "base"),
        "judge_model": rows[0]["judge_model"] if rows else None,
        "judge_effort": rows[0]["judge_effort"] if rows else None,
        "k_repeats": k,
        "consistency_rate": consistency_rate,
        "exact_match_rate": exact_match_rate,
        "is_unanimous": is_unanimous,
        "majority_accuracy": majority_acc,
        "majority_is_success": maj_succ,
        "engine_outcome_changed": compute_outcome_changed(scene_id, eng_succ),
        "llm_outcome_changed": compute_outcome_changed(scene_id, maj_succ),
        "majority_results": majority_results,
        "validate": state_info["validate"],
        "tokens": tot_tok,
        "input_tokens": tot_inp,
        "output_tokens": tot_out,
        "cost_usd": tot_cost,
        "latency_ms": round(sum(latencies), 1),
        "mean_latency_ms": round(sum(latencies) / len(latencies), 1) if latencies else 0.0,
    }
    if scene_id:
        out["engine_result"] = {"is_success": eng_succ, "filter_passed": True}
    return out

# ───────────────── 3. 실행 ─────────────────
def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("log_dirs", nargs="+", help="탐색 로그 폴더 (여러 개 가능)")
    ap.add_argument("--model", default="gemini-3.1-pro")
    ap.add_argument("--task-group", default="규칙형", choices=["규칙형", "계산형", "충돌형"],
                    help="과제 그룹 열 값 (규칙형, 계산형, 충돌형)")
    ap.add_argument("--log-root", default=None,
                    help="rejudge/*.jsonl 입력 시 원본 observation 복원에 쓸 LLM_logs 상위 경로")
    ap.add_argument("--dummy", action="store_true", help="API 없이 가짜 판정관으로 흐름 확인")
    ap.add_argument("--limit", type=int, default=None, help="상태 몇 개만 (테스트용, 앞에서부터)")
    ap.add_argument("--sample", type=int, default=None,
                    help="상태 N개를 레벨별로 고르게 무작위 추출 (seed 고정, 모델이 달라도 같은 상태)")
    ap.add_argument("--priority",
                    default="too_big,too_heavy,path_blocked,hand_full,wrong_key,no_key,container_closed,door_locked",
                    help="--sample 때 이 실패 유형 선택지가 있는 상태는 전부 포함 (쉼표로 구분, 빈 문자열이면 끔)")
    ap.add_argument("--dry-run", action="store_true", help="API 호출 없이 판정할 개수만 출력")
    ap.add_argument("--repeats", type=int, default=1, help="반복 판정 횟수 (일관성 지표용)")
    ap.add_argument("--repeat-states", type=int, default=None,
                    help="반복 판정할 상태 수 (무작위, seed 고정). 나머지는 1번만")
    ap.add_argument("--effort", default="low", choices=["low", "medium", "high", "default"],
                    help="판정 모델의 추론(생각) 양. 세 회사 모두 같은 수준으로 맞춤 (기본 low, 비용 절감)")
    # 동시 요청 및 RPM 한도 CLI 옵션
    ap.add_argument("--concurrency", type=int, default=None, help="동시 요청 수 (미지정 시 모델별 기본 한도 적용)")
    ap.add_argument("--rpm", type=int, default=None, help="분당 최대 요청 수 한도 (미지정 시 모델별 기본 한도 적용)")
    ap.add_argument("--min-interval", type=float, default=0.0, help="호출 사이 최소 간격(초)")
    ap.add_argument("--out", default=None, help="결과 파일 (기본: rejudge/rejudge_<모델>.jsonl)")
    args = ap.parse_args()

    llm_client.MIN_INTERVAL = 0.0
    llm_client_common.MIN_INTERVAL = 0.0

    default_lim = get_default_limits(args.model, is_dummy=args.dummy)
    concurrency = args.concurrency if args.concurrency is not None else default_lim["concurrency"]
    rpm = 0 if args.dummy else (args.rpm if args.rpm is not None else default_lim["rpm"])
    min_interval = 0.0 if args.dummy else args.min_interval

    states, n_files, skipped = collect_states(
        args.log_dirs, default_task_group=args.task_group, log_root=args.log_root
    )
    states.sort(key=lambda s: (s["task_group"], s["level"] or 0, s["state_id"]))

    group_counts = Counter(s["task_group"] for s in states)
    group_str = ", ".join(f"{k} {v}개" for k, v in group_counts.items()) or "없음"
    print(
        f"로그 {n_files}개 → 고유 상태 {len(states)}개 ({group_str}) "
        f"(제외: dummy {skipped['dummy']}, 상태 없음 {skipped['no_obs']}, "
        f"validate 없음 {skipped['no_validate']}, filter_passed 제외 {skipped.get('filtered_out', 0)})"
    )
    if args.sample and args.sample < len(states):
        rng = random.Random(42)
        prio_reasons = {r.strip() for r in args.priority.split(",") if r.strip()}
        # 1) 우선 유형(물리 제약 등) 선택지가 있는 상태는 전부 포함
        prio = [s for s in states
                if any((not v["success"]) and v["fail_reason"] in prio_reasons for v in s["validate"])]
        if len(prio) > args.sample:
            print(f"⚠️ 우선 포함 상태가 {len(prio)}개로 --sample {args.sample}보다 많아서 전부 포함합니다")
        # 2) 나머지는 레벨별로 고르게 무작위로 채움
        rest = [s for s in states if s not in prio]
        need = max(0, args.sample - len(prio))
        by_lv = {}
        for s in rest:
            by_lv.setdefault(s["level"], []).append(s)
        fill = []
        if need and by_lv:
            per = need // len(by_lv)
            for lv in sorted(by_lv, key=lambda x: x or 0):
                fill += rng.sample(by_lv[lv], min(per, len(by_lv[lv])))
            left = [s for s in rest if s not in fill]
            fill += rng.sample(left, min(need - len(fill), len(left)))
        states = sorted(prio + fill, key=lambda s: (s["level"] or 0, s["state_id"]))
        cnt = {}
        for s in states:
            for v in s["validate"]:
                if not v["success"] and v["fail_reason"] in prio_reasons:
                    cnt[v["fail_reason"]] = cnt.get(v["fail_reason"], 0) + 1
        print(f"추출 {len(states)}개 = 우선 포함 {len(prio)}개 + 레벨별 무작위 {len(fill)}개 | "
              + ", ".join(f"L{lv} {sum(1 for s in states if s['level'] == lv)}"
                          for lv in sorted({s['level'] for s in states}, key=lambda x: x or 0)))
        print("  우선 유형 선택지 수: " + (", ".join(f"{k} {v}" for k, v in sorted(cnt.items())) or "없음"))
    if args.limit:
        states = states[: args.limit]

   # --repeat-states 미지정 시 전체 상태를 --repeats 회 반복
    ids = sorted(s["state_id"] for s in states)
    if args.repeats <= 1:
        repeat_ids = set()
    elif args.repeat_states is None or args.repeat_states >= len(ids):
        repeat_ids = set(ids)
    else:
        repeat_ids = set(random.Random(42).sample(ids, args.repeat_states))

    model_name = "dummy" if args.dummy else args.model
    effort = None if args.effort == "default" else args.effort
    out_path = Path(args.out) if args.out else OUT_DIR / f"rejudge_{model_name.replace('/', '_')}_{args.effort}.jsonl"
    maj_jsonl_path = out_path.with_name(out_path.stem + "_majority.jsonl")
    maj_csv_path = out_path.with_name(out_path.stem + "_majority.csv")
    diagnostic_path = out_path.with_name(out_path.stem + "_diagnostics.jsonl")
    out_path.parent.mkdir(parents=True, exist_ok=True)

    done = set()
    existing_by_state = defaultdict(list)
    if out_path.exists():
        for line in out_path.read_text(encoding="utf-8").splitlines():
            if line.strip():
                r = json.loads(line)
                if r.get("results"):  # 빈 결과(호출 실패)는 완료로 안 침 → 다시 판정
                    done.add((r["state_id"], r.get("repeat", 0)))
                    existing_by_state[r["state_id"]].append(r)
    jobs = [(s, rep) for s in states
            for rep in range(args.repeats if s["state_id"] in repeat_ids else 1)
            if (s["state_id"], rep) not in done]
    
    limiter = _RateLimiter(rpm=rpm, min_interval=min_interval)
    judge = make_judge(args.model, dummy_lookup=(states if args.dummy else None), effort=effort, limiter=limiter)
    price = PRICES.get(args.model)

    # 4개 모델 모두 추론 수준 low 적용 여부 출력
    print(f"판정 모델: {model_name} | 추론 수준: {args.effort} (API 적용값: {judge.applied_effort})")
    if args.effort != "low":
        print("⚠️ 경고: 추론 수준이 'low'가 아닙니다. 4개 모델 모두 --effort low 사용을 권장합니다.")
    print(f"반복 k={args.repeats} | 동시 요청: {concurrency} | RPM 한도: {rpm} | min-interval: {min_interval}s")
    print(f"할 일 {len(jobs)}건 (이미 완료 {len(done)}건) → {out_path}")
    if args.dry_run:
        print("--dry-run: 여기서 멈춤 (API 호출 없음). 할 일 건수 × 상태당 비용 = 예상 비용")
        return

    write_lock = threading.Lock()
    stop_event = threading.Event()
    tot = {"n": 0, "empty": 0, "inp": 0, "out": 0, "ms": 0.0}

    def save_errors(s, rep, final_status):
        if not judge.model.errors:
            return
        try:
            secrets = [v for k, v in os.environ.items()
                       if v and (k.endswith("_API_KEY") or k.endswith("_TOKEN"))]
            secrets += [getattr(m, "_API_KEY", None) for m in (llm_client, llm_client_common)]

            def redact(value):
                if value is None:
                    return None
                for secret in secrets:
                    if secret:
                        value = value.replace(secret, "[REDACTED]")
                return re.sub(r'''(?i)((?:api[_-]?key|authorization)\s*[=:]\s*["']?(?:Bearer\s+)?)[^"'\s,&}]+''',
                              r"\1[REDACTED]", value)

            rows = [{"judge_model": model_name, "task_group": s["task_group"],
                     "sample_id": s.get("sample_id", s["state_id"]), "repeat": rep,
                     **error, "message": redact(error["message"]),
                     "raw_response": redact(error["raw_response"]), "final_status": final_status}
                    for error in judge.model.errors]
            with write_lock:
                with open(diagnostic_path, "a", encoding="utf-8") as df:
                    for row in rows:
                        df.write(json.dumps(row, ensure_ascii=False) + "\n")
        except Exception as e:
            print(f"⚠️ 진단 로그 저장 실패 ({type(e).__name__}) → 판정은 계속합니다.")

    def run_job(s, rep):
        if stop_event.is_set():
            return None
        candidates = [v["action"] for v in s["validate"]]
        judge.model.reset()
        try:
            out = judge.evaluate_candidates(s["observation"], candidates)
        except DailyQuotaExceeded as e:
            stop_event.set()
            save_errors(s, rep, "quota_exceeded")
            print(f"\n🛑 하루 한도 소진 → 여기서 멈춤. 같은 명령을 다시 실행하면 이어서 진행.\n   {e}")
            return None
        save_errors(s, rep, "success" if out.get("results") else "failed")
        rec = judge.model
        cost = round((rec.inp * price["input"] + rec.out * price["output"]) / 1e6, 6) if price else None
        res_list = out.get("results", [])

        scene_id = s.get("scene_id", "")
        eng_succ = bool(s["validate"][0]["success"]) if scene_id else None
        llm_succ = bool(res_list[0]["success"]) if (scene_id and res_list) else None

        row = {
            "state_id": s["state_id"],
            "sample_id": s.get("sample_id", s["state_id"]),
            "scene_id": scene_id,
            "task_group": s["task_group"],
            "source_log": s["source_log"],
            "level": s["level"],
            "variant": s.get("variant", "base"),
            "judge_model": model_name,
            "judge_effort": args.effort,
            "prompt_condition": "physics" if scene_id else "full",
            "repeat": rep,
            "results": res_list,
            "validate": s["validate"],
            "engine_outcome_changed": compute_outcome_changed(scene_id, eng_succ),
            "llm_outcome_changed": compute_outcome_changed(scene_id, llm_succ),
            "tokens": rec.inp + rec.out,
            "input_tokens": rec.inp,
            "output_tokens": rec.out,
            "latency_ms": round(rec.ms, 1),
            "cost_usd": cost,
            "n_occurrences": s["n_occurrences"],
        }
        if scene_id:
            row["engine_result"] = {"is_success": eng_succ, "filter_passed": True}
            row["llm_is_success"] = llm_succ
        return row
    
    with open(out_path, "a", encoding="utf-8") as f:
        with ThreadPoolExecutor(max_workers=max(1, concurrency)) as pool:
            futures = [pool.submit(run_job, s, rep) for s, rep in jobs]
            for i, fut in enumerate(as_completed(futures), 1):
                row = fut.result()
                if row is None:
                    continue
                with write_lock:
                    tot["n"] += 1
                    if not row["results"]:
                        tot["empty"] += 1
                        if tot["empty"] >= 3 and tot["empty"] == tot["n"]:
                            stop_event.set()
                            print("\n🛑 처음부터 3건 연속 실패 → 모델 이름·API 키를 확인하세요. 위의 '판정 LLM 에러' 메시지 참고")
                        continue
                    f.write(json.dumps(row, ensure_ascii=False) + "\n")
                    f.flush()
                    existing_by_state[row["state_id"]].append(row)
                    tot["inp"] += row["input_tokens"]
                    tot["out"] += row["output_tokens"]
                    tot["ms"] += row["latency_ms"]
                    if i % 10 == 0 or i == len(jobs):
                        print(f"  {i}/{len(jobs)} 완료")

    # 상태별 k회 다수결 판정 및 일관성 summary 저장 (JSONL + CSV)
    summaries = []
    for s in states:
        s_rows = existing_by_state.get(s["state_id"], [])
        if s_rows:
            summaries.append(compute_majority_summary(s, s_rows))

    if summaries:
        with open(maj_jsonl_path, "w", encoding="utf-8") as mf:
            for sm in summaries:
                mf.write(json.dumps(sm, ensure_ascii=False) + "\n")

        csv_fields = [
            "state_id", "sample_id", "scene_id", "task_group", "level", "variant",
            "judge_model", "judge_effort", "k_repeats", "consistency_rate",
            "exact_match_rate", "is_unanimous", "majority_accuracy",
            "engine_outcome_changed", "llm_outcome_changed",
            "tokens", "input_tokens", "output_tokens", "cost_usd",
            "latency_ms", "mean_latency_ms",
        ]
        with open(maj_csv_path, "w", encoding="utf-8-sig", newline="") as cf:
            writer = csv.DictWriter(cf, fieldnames=csv_fields, extrasaction="ignore")
            writer.writeheader()
            writer.writerows(summaries)

    if tot["n"]:
        print("\n===== 요약 =====")
        print(f"판정 {tot['n']}건 | 응답 실패(빈 결과, 저장 안 함 → 다시 실행하면 재시도) {tot['empty']}건")
        print(f"토큰: 입력 {tot['inp']:,} / 출력 {tot['out']:,} | 평균 응답 {tot['ms'] / tot['n']:.0f}ms")
        if price:
            c = (tot["inp"] * price["input"] + tot["out"] * price["output"]) / 1e6
            print(f"비용: ${c:.4f} (상태당 ${c / tot['n']:.5f})")
        else:
            print("비용: PRICES에 이 모델 가격을 넣으면 계산됨")

    # 과제 그룹별(규칙형, 계산형, 충돌형) 다수결 및 반복 일관성 summary 출력
    if summaries:
        print("\n===== 과제 그룹별 다수결 · 일관성 요약 =====")
        by_group = defaultdict(list)
        for sm in summaries:
            by_group[sm["task_group"]].append(sm)
        for grp, items in by_group.items():
            n = len(items)
            acc = sum(x["majority_accuracy"] for x in items) / n * 100
            cons = sum(x["consistency_rate"] for x in items) / n * 100
            unan = sum(1 for x in items if x["is_unanimous"]) / n * 100
            g_tok = sum(x["tokens"] for x in items)
            g_lat = sum(x["mean_latency_ms"] for x in items) / n
            g_costs = [x["cost_usd"] for x in items if x["cost_usd"] is not None]
            cost_str = f"${sum(g_costs):.4f}" if g_costs else "N/A"
            print(
                f"[{grp}] 상태 {n}개 | 다수결 정확도: {acc:.2f}% | "
                f"일관성: {cons:.2f}% (만장일치 {unan:.1f}%) | "
                f"토큰: {g_tok:,} | 비용: {cost_str} | 평균 지연: {g_lat:.0f}ms"
            )
        print(f"다수결 요약 저장: {maj_jsonl_path}, {maj_csv_path}")

if __name__ == "__main__":
    main()

