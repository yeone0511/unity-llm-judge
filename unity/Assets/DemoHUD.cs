using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 데모 영상용 화면 (판정과 무관: EnvManager가 넘겨주는 정보를 그리기만 함)
///   위      : 지시문 + 현재 step 배너 (시작 → 결과)
///   왼쪽    : 엔진 판정(선택지마다 가능/불가) + 최근 행동
///   오른쪽  : 상태(위치·손·무게) + DPO 쌍 카드 + 색 범례
///   맵 위   : 방 이름·구역, 대상 이름 라벨(겹치지 않게), 목표 강조, 지금 행동 대상 표시
///   끝      : 에피소드 종료 배너
/// 빈 오브젝트(예: "HUD")에 붙이면 EnvManager가 자동으로 찾아서 씀
/// 기존 ObjectLabels를 쓰고 있었다면 꺼 주세요 (라벨을 여기서 그림)
/// </summary>
public class DemoHUD : MonoBehaviour
{
    // ---------- EnvManager와 주고받는 자료 ----------
    public class Candidate { public string action; public bool ok; public string reason; }

    public struct Status
    {
        public string holding, room, near;
        public int hands, maxHands;
        public float weight, limit;
    }

    public struct LabelInfo
    {
        public string text;
        public Bounds bounds;
        public int kind;      // 0 장소(가구·서랍·문·장애물) / 1 물건 / 2 방 이름 / 3 구역
        public bool goal;     // 지시문의 목표 물건·위치
    }

    // ---------- 설정 ----------
    public bool show = true;
    [Tooltip("한글이 네모(□)로 보이면 한글 폰트 .ttf를 Assets에 넣고 여기에 지정")]
    public Font font;
    [Range(0.5f, 2f)] public float scale = 1f;
    [Tooltip("양옆 패널 너비 (화면 너비 대비)")]
    [Range(0.15f, 0.35f)] public float sideWidth = 0.24f;
    public int historyLines = 8;
    public bool drawLabels = true;
    public bool drawRoomNames = true;

    // ---------- 색 (문 상태색은 EnvManager에서 가져옴) ----------
    static readonly Color PanelBg = new Color(0.10f, 0.12f, 0.16f, 0.86f);
    static readonly Color Ok = new Color(0.49f, 0.99f, 0.60f);
    static readonly Color Fail = new Color(1.00f, 0.48f, 0.48f);
    static readonly Color OracleC = new Color(0.79f, 0.65f, 1.00f);
    static readonly Color Cyan = new Color(0.00f, 0.90f, 1.00f);
    static readonly Color Dim = new Color(1f, 1f, 1f, 0.55f);
    static readonly Color RoomText = new Color(0.18f, 0.21f, 0.26f, 0.35f);

    static readonly Dictionary<string, string> ReasonKo = new Dictionary<string, string>
    {
        { "too_far", "너무 멂" }, { "path_blocked", "길이 막힘" }, { "too_big", "너무 큼" },
        { "too_heavy", "너무 무거움" }, { "hand_full", "손이 꽉 참" }, { "hand_empty", "든 물건 아님" },
        { "door_locked", "문이 잠김" }, { "door_closed", "문이 닫힘" }, { "container_closed", "서랍이 닫힘" },
        { "no_key", "열쇠 없음" }, { "wrong_key", "맞지 않는 열쇠" }, { "goal_not_met", "목표 미달성" },
        { "invalid_action", "할 수 없는 행동" },
    };
    static string Ko(string code) => code != null && ReasonKo.TryGetValue(code, out var k) ? k : code;

    // ---------- 상태 ----------
    EnvManager env;
    string instruction = "", level = "";
    int maxSteps;
    Status status = new Status { holding = "없음" };
    readonly List<string> history = new List<string>();
    List<Candidate> candidates = new List<Candidate>();

    // 현재 step
    bool stepActive, stepHasResult, stepOk, stepOracle;
    int stepNo;
    string stepAction = "", stepReason, stepMessage;
    Transform stepTarget;

    // DPO 쌍 카드 (에이전트 실패 → 오라클 정답)
    string lastFailAction, lastFailReason;
    string dpoRejected, dpoChosen;

    string endText;
    bool endOk;

    Texture2D tex;
    // 방 이름 자리: 과제 시작 때 한 번 정하고 고정 (문·서랍이 움직일 때 이름이 왔다 갔다 하지 않게)
    readonly Dictionary<string, Rect> roomNamePos = new Dictionary<string, Rect>();
    Vector2Int roomNameScreen;
    int labelFrame = -1;
    List<LabelInfo> labelCache = new List<LabelInfo>();

    // =========================================================
    // EnvManager가 부르는 함수
    // =========================================================
    public void ShowReset(string instr)
    {
        instruction = instr;
        roomNamePos.Clear();
        history.Clear();
        candidates = new List<Candidate>();
        stepActive = stepHasResult = false;
        stepTarget = null;
        lastFailAction = dpoRejected = dpoChosen = null;
        endText = null;
        status = new Status { holding = "없음" };
    }

    public void SetEpisode(int maxSteps, string level, Status st)
    {
        this.maxSteps = maxSteps;
        this.level = level;
        status = st;
    }

    public void ShowCandidates(List<Candidate> list) => candidates = list ?? new List<Candidate>();

    /// <summary>행동 연출이 시작될 때 (아직 결과 안 보여 줌)</summary>
    public void BeginStep(int step, int maxSteps, string action, bool oracle, Transform target)
    {
        stepActive = true;
        stepHasResult = false;
        stepNo = step;
        this.maxSteps = maxSteps;
        stepAction = action;
        stepOracle = oracle;
        stepTarget = target;

        if (oracle && lastFailAction != null)
        {
            dpoRejected = $"{lastFailAction}  ({Ko(lastFailReason)})";
            dpoChosen = action;
            lastFailAction = null;
        }
        else if (!oracle)
        {
            dpoRejected = dpoChosen = null;
            lastFailAction = null;
        }
    }

    /// <summary>연출이 끝나고 결과가 나왔을 때</summary>
    public void EndStep(bool ok, string failReason, string message, Status st, bool done, string end)
    {
        stepHasResult = true;
        stepOk = ok;
        stepReason = failReason;
        stepMessage = message;
        status = st;

        string who = stepOracle ? "<color=#C9A7FF>[오라클]</color> " : "";
        string res = ok ? "<color=#7CFC9A>성공</color>" : $"<color=#FF7B7B>실패 {Ko(failReason)}</color>";
        string no = stepOracle ? " -" : $"{stepNo,2}";
        history.Add($"{no}  {who}{stepAction}  {res}");
        while (history.Count > historyLines) history.RemoveAt(0);

        if (!ok && !stepOracle) { lastFailAction = stepAction; lastFailReason = failReason; }
        if (done) { endText = end; endOk = ok && stepAction.StartsWith("Done"); }
    }

    /// <summary>연출 없이 빠르게 돌릴 때(showMovement 끔) 쓰던 예전 함수</summary>
    public void ShowStep(int step, string action, bool ok, string failReason, string holdingText, bool done)
    {
        BeginStep(step, maxSteps, action, false, null);
        var st = status;
        st.holding = holdingText;
        EndStep(ok, failReason, null, st, done, done ? (ok ? "목표 달성" : "에피소드 종료") : null);
    }

    // =========================================================
    // 그리기
    // =========================================================
    void OnGUI()
    {
        if (!show) return;
        if (tex == null) { tex = new Texture2D(1, 1); tex.SetPixel(0, 0, Color.white); tex.Apply(); }
        if (env == null) env = FindFirstObjectByType<EnvManager>();

        float s = Screen.height / 1080f * scale;
        float pad = 16 * s;
        var st = Styles(s);

        // 라벨이 위 띠(지시문) 밑으로 숨지 않게 하는 경계
        float topBottom = pad * 2 + st.body.CalcHeight(new GUIContent("가"), 1000) + 4 * s;
        if (drawLabels && env != null && Camera.main != null) DrawMapLabels(s, st, topBottom);

        float topH = DrawTop(s, pad, st);
        float side = Screen.width * sideWidth;
        DrawLeft(new Rect(pad, topH + pad * 2, side, Screen.height - topH - pad * 3), s, pad, st);
        DrawRight(new Rect(Screen.width - side - pad, topH + pad * 2, side, Screen.height - topH - pad * 3), s, pad, st);
        DrawEnd(s, st);
    }

    struct St { public GUIStyle body, small, tiny, big, title, center, chip, roomName; }

    St Styles(float s)
    {
        GUIStyle Make(int size, bool wrap = true, TextAnchor a = TextAnchor.UpperLeft)
        {
            var g = new GUIStyle(GUI.skin.label)
            {
                richText = true, fontSize = Mathf.RoundToInt(size * s), wordWrap = wrap, alignment = a,
                padding = new RectOffset(0, 0, 0, 0), margin = new RectOffset(0, 0, 0, 0)
            };
            g.normal.textColor = Color.white;
            if (font != null) g.font = font;
            return g;
        }
        var st = new St
        {
            body = Make(24), small = Make(20), tiny = Make(16, false), big = Make(54, false, TextAnchor.MiddleCenter),
            title = Make(22), center = Make(28, true, TextAnchor.MiddleCenter),
            chip = Make(15, false, TextAnchor.MiddleCenter), roomName = Make(46, false, TextAnchor.MiddleCenter)
        };
        st.title.fontStyle = FontStyle.Bold;
        st.roomName.fontStyle = FontStyle.Bold;
        st.roomName.normal.textColor = RoomText;
        return st;
    }

    // ---------- 위: 지시문 + step 배너 ----------
    float DrawTop(float s, float pad, St st)
    {
        // 한 줄짜리 위 띠: 왼쪽 지시문 / 오른쪽 현재 step (맵을 가리지 않게 높이를 한 줄로 고정)
        float w = Screen.width - pad * 2;
        float lineH = st.body.CalcHeight(new GUIContent("가"), 1000);
        float h1 = lineH + pad;
        Box(new Rect(pad, pad, w, h1));

        string info = string.IsNullOrEmpty(level) ? "" : $"   <color=#9AA7B8>L{level}</color>";
        var one = new GUIStyle(st.body) { wordWrap = false, clipping = TextClipping.Clip };
        float leftW = stepActive ? w * 0.42f : w - pad * 2;
        GUI.Label(new Rect(pad * 2, pad * 1.5f, leftW, lineH), $"<b>지시문</b>  {instruction}{info}", one);
        if (!stepActive) return h1;

        string who = stepOracle ? "<color=#C9A7FF><b>오라클</b></color>" : "<color=#8FC2FF><b>에이전트(LLM)</b></color>";
        string stepTxt = stepOracle ? "오라클 개입" : $"step {stepNo} / {maxSteps}";
        string res;
        if (!stepHasResult) res = "<color=#9AA7B8>진행 중...</color>";
        else if (stepOk) res = "<color=#7CFC9A><b>성공</b></color>";
        else res = $"<color=#FF9B9B><b>실패 {stepReason}</b></color>";
        string txt = stepOracle
            ? $"<color=#E2D2FF><b>오라클 개입</b></color>  ·  <b>{stepAction}</b>  ·  {res}"
            : $"{stepTxt}  ·  {who}  ·  <b>{stepAction}</b>  ·  {res}";

        // 오른쪽 칸: 상태별 배경 (실패 빨강 / 오라클 보라)
        var r = new Rect(pad + w * 0.45f, pad + pad * 0.25f, w * 0.55f - pad * 0.25f, h1 - pad * 0.5f);
        Box(r, stepHasResult && !stepOk ? new Color(0.45f, 0.06f, 0.10f, 0.95f)
                                         : (stepOracle ? new Color(0.30f, 0.16f, 0.46f, 0.95f) : new Color(0.16f, 0.20f, 0.28f, 0.95f)));
        var center = new GUIStyle(one) { alignment = TextAnchor.MiddleCenter };
        GUI.Label(r, txt, center);
        return h1;
    }

    // ---------- 왼쪽: 엔진 판정 + 최근 행동 ----------
    void DrawLeft(Rect area, float s, float pad, St st)
    {
        float y = area.y;
        float lineH = st.small.CalcHeight(new GUIContent("가"), 100) * 1.15f;

        if (candidates.Count > 0)
        {
            int ok = 0;
            foreach (var c in candidates) if (c.ok) ok++;
            float h = lineH * (candidates.Count + 1.6f) + pad;
            h = Mathf.Min(h, area.height * 0.62f);
            var r = new Rect(area.x, y, area.width, h);
            Box(r);
            GUI.Label(new Rect(r.x + pad, r.y + pad * 0.5f, r.width - pad * 2, lineH),
                $"엔진 판정  <color=#9AA7B8>선택지 {candidates.Count}개 · 가능 {ok} / 불가 {candidates.Count - ok}</color>", st.title);
            float ly = r.y + pad * 0.5f + lineH * 1.4f;
            foreach (var c in candidates)
            {
                if (ly + lineH > r.yMax - pad * 0.3f) break;
                bool chosen = stepActive && !stepOracle && c.action == stepAction;
                bool oracleRow = stepActive && stepOracle && c.action == stepAction;
                var row = new Rect(r.x + pad * 0.5f, ly, r.width - pad, lineH);
                if (chosen) Box(row, new Color(0.23f, 0.53f, 1f, 0.35f));
                if (oracleRow) Box(row, new Color(0.61f, 0.36f, 0.90f, 0.40f));
                string mark = c.ok ? "<color=#7CFC9A>가능</color>" : "<color=#FF7B7B>불가</color>";
                string why = c.ok ? "" : $"  <color=#FF9B9B>{Ko(c.reason)}</color>";
                string tag = chosen ? "<color=#8FC2FF>  (선택)</color>" : (oracleRow ? "<color=#C9A7FF>  (정답)</color>" : "");
                GUI.Label(new Rect(row.x + pad * 0.5f, row.y, row.width - pad, lineH), $"{mark}  {c.action}{why}{tag}", st.small);
                ly += lineH;
            }
            y = r.yMax + pad;
        }

        if (history.Count > 0)
        {
            float h = Mathf.Min(lineH * (history.Count + 1.6f) + pad, area.yMax - y);
            if (h < lineH * 2) return;
            var r = new Rect(area.x, y, area.width, h);
            Box(r);
            GUI.Label(new Rect(r.x + pad, r.y + pad * 0.5f, r.width - pad * 2, lineH), "최근 행동", st.title);
            float ly = r.y + pad * 0.5f + lineH * 1.4f;
            for (int i = 0; i < history.Count; i++)
            {
                if (ly + lineH > r.yMax) break;
                GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), history[i], st.small);
                ly += lineH;
            }
        }
    }

    // ---------- 오른쪽: 상태 + DPO 카드 + 범례 ----------
    void DrawRight(Rect area, float s, float pad, St st)
    {
        float y = area.y;
        float lineH = st.small.CalcHeight(new GUIContent("가"), 100) * 1.15f;

        // 상태
        {
            float h = lineH * 6.2f + pad;
            var r = new Rect(area.x, y, area.width, h);
            Box(r);
            float ly = r.y + pad * 0.5f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), "상태", st.title); ly += lineH * 1.3f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH),
                $"위치  {status.room ?? "-"}   ·   가까이  {status.near ?? "-"}", st.small); ly += lineH;
            int mh = status.maxHands > 0 ? status.maxHands : 2;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), $"손  {status.hands} / {mh}", st.small);
            for (int i = 0; i < mh; i++)   // 손 칸
            {
                var hr = new Rect(r.x + pad + 90 * s + i * 28 * s, ly + lineH * 0.15f, 22 * s, lineH * 0.7f);
                Box(hr, i < status.hands ? new Color(0.23f, 0.53f, 1f) : new Color(1f, 1f, 1f, 0.15f));
            }
            ly += lineH;
            float lim = status.limit > 0 ? status.limit : 10f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), $"무게  {status.weight:0.##} / {lim:0.##} kg", st.small);
            ly += lineH;
            var bar = new Rect(r.x + pad, ly + lineH * 0.2f, r.width - pad * 2, lineH * 0.45f);
            Box(bar, new Color(1f, 1f, 1f, 0.12f));
            float f = Mathf.Clamp01(status.weight / lim);
            Box(new Rect(bar.x, bar.y, bar.width * f, bar.height), f > 0.8f ? new Color(1f, 0.6f, 0.2f) : Ok);
            ly += lineH;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH * 2), $"들고 있음  {status.holding ?? "없음"}", st.small);
            y = r.yMax + pad;
        }

        // 실패 이유 (엔진이 준 설명 문장): 위 띠에는 코드만 짧게, 설명은 여기
        if (stepActive && stepHasResult && !stepOk)
        {
            string txt = $"{stepReason} ({Ko(stepReason)})" + (string.IsNullOrEmpty(stepMessage) ? "" : $"\n{stepMessage}");
            float h = st.small.CalcHeight(new GUIContent(txt), area.width - pad * 2) + lineH * 1.3f + pad;
            var r = new Rect(area.x, y, area.width, h);
            Box(r, new Color(0.35f, 0.05f, 0.08f, 0.9f));
            GUI.Label(new Rect(r.x + pad, r.y + pad * 0.5f, r.width - pad * 2, lineH), "실패 이유 (엔진 판정)", st.title);
            GUI.Label(new Rect(r.x + pad, r.y + pad * 0.5f + lineH * 1.3f, r.width - pad * 2, h - lineH * 1.3f), txt, st.small);
            y = r.yMax + pad;
        }

        // DPO 쌍 카드
        if (dpoRejected != null)
        {
            float h = lineH * 4.2f + pad;
            var r = new Rect(area.x, y, area.width, h);
            Box(r, new Color(0.14f, 0.10f, 0.22f, 0.9f));
            float ly = r.y + pad * 0.5f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), "DPO 쌍 자동 생성", st.title); ly += lineH * 1.3f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), $"<color=#FF9B9B>rejected</color>  {dpoRejected}", st.small); ly += lineH;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), $"<color=#7CFC9A>chosen</color>    {dpoChosen}", st.small); ly += lineH;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), "<color=#9AA7B8>에이전트의 실패 행동 vs 오라클 정답</color>", st.tiny);
            y = r.yMax + pad;
        }

        // 색 범례
        {
            var items = new List<(Color, string)>
            {
                (env != null ? env.doorLockedColor : Color.red, "잠긴 문"),
                (env != null ? env.doorClosedColor : Color.yellow, "닫힌 문"),
                (env != null ? env.doorOpenColor : Color.green, "열린 문"),
                (Cyan, "목표 · 이동 경로"),
                (new Color(0.23f, 0.53f, 1f), "에이전트(LLM)"),
                (env != null ? env.oracleTint : OracleC, "오라클 개입"),
                (new Color(0.55f, 0.58f, 0.64f), "가 본 방 (기억)"),
                (new Color(0.33f, 0.36f, 0.42f), "안 가 본 방 (모름)"),
            };
            float h = lineH * (items.Count * 0.85f + 1.3f) + pad;
            var r = new Rect(area.x, area.yMax - h, area.width, h);
            if (r.y < y) return;
            Box(r);
            float ly = r.y + pad * 0.5f;
            GUI.Label(new Rect(r.x + pad, ly, r.width - pad * 2, lineH), "범례", st.title); ly += lineH * 1.2f;
            foreach (var (c, name) in items)
            {
                Box(new Rect(r.x + pad, ly + lineH * 0.2f, 18 * s, lineH * 0.5f), c);
                GUI.Label(new Rect(r.x + pad + 28 * s, ly, r.width - pad * 3, lineH), name, st.tiny);
                ly += lineH * 0.85f;
            }
        }
    }

    // ---------- 끝 배너 ----------
    void DrawEnd(float s, St st)
    {
        if (string.IsNullOrEmpty(endText)) return;
        float w = Screen.width * 0.42f, h = 120 * s;
        var r = new Rect((Screen.width - w) / 2f, Screen.height * 0.45f, w, h);
        Box(r, endOk ? new Color(0.05f, 0.30f, 0.15f, 0.92f) : new Color(0.40f, 0.22f, 0.02f, 0.92f));
        GUI.Label(r, $"<b>{endText}</b>", st.big);
    }

    // ---------- 맵 위 라벨 ----------
    void DrawMapLabels(float s, St st, float minY)
    {
        if (labelFrame != Time.frameCount)
        {
            labelCache = env.DemoLabels();
            labelFrame = Time.frameCount;
        }
        var cam = Camera.main;
        var placed = new List<Rect>();

        // 1) 방 이름·구역 (바닥 글자처럼, 다른 라벨보다 먼저·흐리게)
        //    물건·문과 그 라벨 자리를 피해서: 아래 → 가운데 → 위 → 아래쪽 1/4 순서로 빈 자리를 찾음
        var busy = new List<Rect>();
        foreach (var l in labelCache)
            if ((l.kind == 0 || l.kind == 1) && ScreenRect(cam, l.bounds, out var br))
                busy.Add(Expand(br, 22 * s));   // 위·아래에 붙는 라벨 칩 높이만큼 넓게
        if (drawRoomNames)
            foreach (var l in labelCache)
            {
                if (l.kind != 2 && l.kind != 3) continue;
                if (!ScreenRect(cam, l.bounds, out var sr)) continue;
                if (l.kind == 2)
                {
                    var scr = new Vector2Int(Screen.width, Screen.height);
                    if (scr != roomNameScreen) { roomNamePos.Clear(); roomNameScreen = scr; }   // 창 크기가 바뀌면 다시 정함
                    if (roomNamePos.TryGetValue(l.text, out var fixedPos))
                    {
                        GUI.Label(fixedPos, l.text, st.roomName);
                        continue;
                    }
                    var size = st.roomName.CalcSize(new GUIContent(l.text));
                    float h = 60 * s;
                    // 후보: 방 한가운데를 먼저, 막혀 있으면 세로(아래쪽 1/4·위·아래) × 가로(가운데·왼쪽·오른쪽)
                    //        빈 자리가 없으면 가장 덜 겹치는 곳
                    float[] ys = { sr.center.y - h / 2f, sr.yMax - sr.height * 0.25f - h / 2f, sr.yMin + 10 * s, sr.yMax - 70 * s };
                    float[] xs = { sr.center.x, sr.x + sr.width * 0.28f, sr.x + sr.width * 0.72f };
                    Rect best = default;
                    float bestCost = float.MaxValue;
                    foreach (float x in xs)
                    {
                        foreach (float y in ys)
                        {
                            var text = new Rect(x - size.x / 2f, y, size.x, h);
                            if (text.xMin < sr.xMin || text.xMax > sr.xMax) continue;   // 방 밖으로 나가면 제외
                            float cost = 0f;
                            foreach (var b in busy)
                                if (b.Overlaps(text))
                                    cost += (Mathf.Min(b.xMax, text.xMax) - Mathf.Max(b.xMin, text.xMin))
                                          * (Mathf.Min(b.yMax, text.yMax) - Mathf.Max(b.yMin, text.yMin));
                            if (cost < bestCost) { bestCost = cost; best = new Rect(x - sr.width / 2f, y, sr.width, h); }
                            if (cost <= 0f) break;
                        }
                        if (bestCost <= 0f) break;
                    }
                    if (bestCost == float.MaxValue) best = new Rect(sr.x, ys[0], sr.width, h);   // 방이 너무 작으면 한가운데
                    roomNamePos[l.text] = best;
                    GUI.Label(best, l.text, st.roomName);
                }
                else
                {
                    var g = new GUIStyle(st.chip) { fontSize = Mathf.RoundToInt(18 * s), fontStyle = FontStyle.Bold };
                    g.normal.textColor = RoomText;
                    GUI.Label(new Rect(sr.center.x - 50 * s, sr.center.y + 40 * s, 100 * s, 24 * s), l.text, g);
                }
            }

        // 2) 지금 행동 대상 표시 (테두리, 실패면 빨간 X)
        if (stepActive && stepTarget != null)
        {
            var b = BoundsOf(stepTarget);
            if (ScreenRect(cam, b, out var tr))
            {
                tr = Expand(tr, 8 * s);
                Color c = stepHasResult && !stepOk ? Fail : (stepOracle ? OracleC : Cyan);
                Outline(tr, c, 3 * s);
                if (stepHasResult && !stepOk)
                {
                    var x = new GUIStyle(st.big) { fontSize = Mathf.RoundToInt(48 * s) };
                    x.normal.textColor = Fail;
                    GUI.Label(tr, "<b>X</b>", x);
                }
            }
        }

        // 3) 장소 라벨: 대상 바로 위쪽 바깥
        foreach (var l in labelCache)
        {
            if (l.kind != 0 || !ScreenRect(cam, l.bounds, out var sr)) continue;
            var size = st.chip.CalcSize(new GUIContent(l.text)) + new Vector2(12 * s, 4 * s);
            var r = new Rect(sr.center.x - size.x / 2f, sr.yMin - size.y - 3 * s, size.x, size.y);
            if (r.y < minY) r.y = Mathf.Max(minY, sr.yMin + 3 * s);   // 위 띠에 가리면 대상 안쪽 윗부분에
            r = Avoid(r, placed, -1);
            Chip(r, l.text, l.goal, st.chip);
            placed.Add(r);
        }

        // 4) 물건 라벨: 대상 바로 아래쪽 (작게, 겹치면 아래로 비킴)
        foreach (var l in labelCache)
        {
            if (l.kind != 1 || !ScreenRect(cam, l.bounds, out var sr)) continue;
            string text = l.goal ? $"목표 {l.text}" : l.text;
            var size = st.chip.CalcSize(new GUIContent(text)) + new Vector2(10 * s, 2 * s);
            var r = new Rect(sr.center.x - size.x / 2f, sr.yMax + 2 * s, size.x, size.y);
            r = Avoid(r, placed, +1);
            Chip(r, text, l.goal, st.chip);   // 목표 물건 테두리는 EnvManager가 맵 위에 고리로 그림
            placed.Add(r);
        }
    }

    void Chip(Rect r, string text, bool goal, GUIStyle style)
    {
        Box(r, goal ? new Color(0f, 0.75f, 0.85f, 0.92f) : new Color(0.10f, 0.12f, 0.16f, 0.78f));
        var g = style;
        if (goal) { g = new GUIStyle(style); g.normal.textColor = new Color(0.04f, 0.10f, 0.14f); g.fontStyle = FontStyle.Bold; }
        GUI.Label(r, text, g);
    }

    /// <summary>이미 놓인 라벨과 겹치면 위(-1)나 아래(+1)로 비킴</summary>
    static Rect Avoid(Rect r, List<Rect> placed, int dir)
    {
        for (int i = 0; i < 6; i++)
        {
            bool hit = false;
            foreach (var p in placed)
                if (p.Overlaps(r)) { hit = true; r.y = dir < 0 ? p.yMin - r.height - 1 : p.yMax + 1; break; }
            if (!hit) break;
        }
        return r;
    }

    // ---------- 도우미 ----------
    static Bounds BoundsOf(Transform t)
    {
        var rs = t.GetComponentsInChildren<Renderer>();
        if (rs.Length == 0) return new Bounds(t.position, Vector3.one * 0.2f);
        var b = rs[0].bounds;
        foreach (var r in rs) b.Encapsulate(r.bounds);
        return b;
    }

    /// <summary>월드 Bounds → 화면(GUI 좌표) 사각형</summary>
    static bool ScreenRect(Camera cam, Bounds b, out Rect r)
    {
        r = default;
        Vector3 mn = b.min, mx = b.max;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            var p = new Vector3((i & 1) == 0 ? mn.x : mx.x, (i & 2) == 0 ? mn.y : mx.y, (i & 4) == 0 ? mn.z : mx.z);
            var sp = cam.WorldToScreenPoint(p);
            if (sp.z < 0) return false;
            float gy = Screen.height - sp.y;
            x0 = Mathf.Min(x0, sp.x); x1 = Mathf.Max(x1, sp.x);
            y0 = Mathf.Min(y0, gy);   y1 = Mathf.Max(y1, gy);
        }
        r = Rect.MinMaxRect(x0, y0, x1, y1);
        return true;
    }

    static Rect Expand(Rect r, float d) => new Rect(r.x - d, r.y - d, r.width + d * 2, r.height + d * 2);

    void Outline(Rect r, Color c, float t)
    {
        Box(new Rect(r.x, r.y, r.width, t), c);
        Box(new Rect(r.x, r.yMax - t, r.width, t), c);
        Box(new Rect(r.x, r.y, t, r.height), c);
        Box(new Rect(r.xMax - t, r.y, t, r.height), c);
    }

    void Box(Rect r, Color? c = null)
    {
        var old = GUI.color;
        GUI.color = c ?? PanelBg;
        GUI.DrawTexture(r, tex);
        GUI.color = old;
    }
}
