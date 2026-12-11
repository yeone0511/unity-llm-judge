using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

// 검수용 장면 재생 도구 (S2). 물리형 샘플 JSONL(pilot_physics.jsonl)에서 sample_id를 골라 화면으로 다시 보고,
// 재생 결과가 파일의 engine_result와 같은지 표시함.
//
// 쓰는 법
// 1. 아무 씬에 빈 GameObject를 만들고 이 컴포넌트를 붙인 뒤 Play (PhysicsSampleGenerator가 붙은 오브젝트는 꺼 둘 것)
// 2. 화면 위 버튼이나 키보드로 이동: ← 이전, → 다음, Space 일시정지, R 다시 재생. sample_id를 입력하고 Enter로 바로 이동
// 3. [전체 검사]는 재생 목록의 샘플을 화면 없이 끝까지 돌려 프로젝트 폴더에 replay_check_<파일이름>.csv로 저장 (재현성 확인)
// 4. idListPath에 sample_id 목록(txt 한 줄에 하나, 또는 sample_id 열이 있는 csv)을 넣으면 그 샘플만 그 순서로 봄
//
// 맞춰 둔 것
// - 장면 생성과 측정은 PhysicsSampleGenerator의 SimStatic / SimDynamic / SimDomino와 같음
//   (같은 생성 순서, 0.01초 간격, 같은 성공 기준). 생성기를 고치면 아래 Build와 StepOnce, Finish도 같이 고쳐야 함
// - 파일 값은 소수 4자리로 저장돼 있어서 그대로 읽으면 생성기가 쓴 float와 조금 달라짐.
//   그래서 생성기가 뽑은 단위(크기와 위치 0.01m, 질량 0.1kg, 도미노 질량 0.01kg)로 다시 맞춘 뒤 장면을 만듦
// - 이상 후보(튀어 오름, 계속 떨림, 겹침)는 검수 기준표의 물리형 이상 기준을 미리 짚어 주는 참고값. 최종 판단은 화면으로
public class PhysicsSampleReplay : MonoBehaviour
{
    [Header("입력 (상대 경로는 프로젝트 폴더 기준)")]
    public string jsonlPath = "pilot_physics.jsonl";
    public string idListPath = "";              // 비우면 파일 전체
    public bool onlyFilterPassed = true;        // 켜면 filter_passed가 true인 샘플만 (실험에 쓰는 샘플)
    public string startSampleId = "";

    [Header("재생")]
    [Range(0.05f, 2f)] public float playbackSpeed = 0.5f;  // 1이면 실제 속도
    public bool autoLoop = false;               // 끝나면 2초 뒤 다시 재생
    public bool setupCamera = true;             // 샘플마다 옆에서 보는 위치로 메인 카메라를 옮김
    public float uiScale = 1f;
    public Font font;                           // 한글이 깨지면 한글 폰트를 넣을 것

    [Header("배경 (규칙형 방과 같은 스타일, 화면에만 보이고 물리에는 영향 없음)")]
    public bool roomBackdrop = true;            // 켜면 기본 하늘과 회색 바닥 대신 규칙형 방의 바닥과 벽으로 보여 줌
    public Material floorMaterial;              // 비우면 규칙형 방 바닥(mat_floor_A)과 같은 색
    public Material wallMaterial;               // 비우면 규칙형 방 벽(mat_wall)과 같은 색
    public float wallZ = 1.0f;                  // 뒷벽 앞면 위치 (m). 물체는 z = -0.15 ~ 0.15 사이에 있음
    public Color wallColor = new Color(0.80f, 0.83f, 0.87f);   // wallMaterial이 비었을 때 벽과 화면 배경 색. 바닥보다 조금 진한 밝은 회색
    [Range(0f, 45f)] public float cameraPitch = 18f;          // 카메라가 아래로 내려다보는 각도 (0이면 정면)
    public Color rampColor = new Color(0.36f, 0.40f, 0.47f);  // 경사로 색 (규칙형 방 벽과 비슷한 회청색)
    public bool showUI = true;                                // 안내 창 표시. 실행 중 H 키로 껐다 켬 (캡처용)

    [Header("전체 검사")]
    public bool runCheckOnStart = false;
    [Range(1, 20)] public int samplesPerFrame = 3;

    [Header("이상 후보 기준 (참고용)")]
    public float bounceSpeed = 1.0f;            // 위쪽 속도가 이보다 크면 튀어 오름 후보 (m/s). 공은 경사로를 벗어난 뒤만 봄
    public float overlapDepth = 0.01f;          // 두 물체가 이보다 깊이 겹치면 겹침(뚫고 지나감) 후보 (m)
    public float jitterPath = 0.01f;            // 마지막 1초 동안 움직인 길이가 이보다 긴데
    public float jitterNet = 0.002f;            // 처음과 끝 위치 차이는 이보다 작으면 계속 떨림 후보 (m). 공은 제외

    // PhysicsSampleGenerator와 같은 값 (PhysicsReproTest 씬의 인스펙터 값과도 같음)
    const float fixedStep = 0.01f, simSeconds = 5f, dominoSimSeconds = 6f;
    const float boxDepth = 0.30f, collapseDisp = 0.05f;
    const float rampLength = 0.6f, rampThickness = 0.02f, rampWidth = 0.3f;
    const float ballRadius = 0.05f, blockDepth = 0.10f, dominoDepth = 0.10f, toppleDeg = 45f;

    // 파일 값과 비교할 때 "일치"로 보는 차이 (파일은 소수 4자리로 반올림돼 있음)
    const float tiltTol = 0.01f, dispTol = 0.0005f;

    static readonly Color cGround = new Color(0.85f, 0.85f, 0.85f), cRamp = new Color(0.45f, 0.45f, 0.45f);
    static readonly Color cBall = new Color(0.9f, 0.2f, 0.2f), cBlock = new Color(0.2f, 0.4f, 0.9f);
    static readonly Color cBottom = new Color(0.55f, 0.45f, 0.35f), cMiddle = new Color(0.35f, 0.65f, 0.4f), cTop = new Color(0.25f, 0.45f, 0.9f);
    const int towerSolverIterations = 20, towerSolverVelocityIterations = 5;   // 생성기 towerSolverIterations와 같게
    static readonly Color cMiddle2 = new Color(0.55f, 0.75f, 0.45f);   // 상자가 많을 때 가운데 상자들을 번갈아 칠함
    static readonly Color cDomino = new Color(0.35f, 0.55f, 0.85f), cLast = new Color(0.95f, 0.6f, 0.15f);
    // 규칙형 방의 mat_floor_A, mat_wall 색
    static readonly Color cRoomFloor = new Color(0.902f, 0.929f, 0.961f), cRoomWall = new Color(0.184f, 0.208f, 0.259f);

    // ---------------- 데이터 ----------------
    class ObjSpec { public string name; public Vector3 size; public float? mass; public Vector3? pos; public Vector3 rot; }

    class Sample
    {
        public string sceneId, sampleId, group, actionType;
        public List<ObjSpec> objs = new List<ObjSpec>();
        public Vector3 dropPos; public float dropHeight, actionValue;
        public bool fileSuccess, filterPassed; public float fileTilt, fileDisp; public int? fileFallen;
        public ObjSpec Get(string n) { return objs.Find(o => o.name == n); }
    }

    class Run
    {
        public Sample s; public bool visible;
        public Scene scene; public PhysicsScene phys;
        public List<Rigidbody> bodies = new List<Rigidbody>();
        public List<string> names = new List<string>();
        public List<Collider> cols = new List<Collider>();
        public List<Collider> statics = new List<Collider>();
        public List<string> staticNames = new List<string>();
        // 생성기와 같은 측정
        public Rigidbody ball, measured; public Rigidbody[] doms; public Vector3[] starts; public Vector3 measuredStart;
        public float dist; public int step, totalSteps, landStep;
        public bool done, contact, success; public float maxTilt, maxDisp; public int fallen = -1;
        public int verdict = -1;   // 0 일치, 1 결과 같음(수치 차이), 2 불일치
        // 이상 후보
        public float maxUp; public string upName = "";
        public float maxOverlap; public string overlapPair = "";
        public Vector3[] prev, windowStart; public float[] path; public List<string> jitter = new List<string>();
        // 화면
        public float xMin, xMax, yMax;
    }

    List<Sample> samples = new List<Sample>();
    int index = 0, pendingIndex = -1, sceneCounter = 0;
    Run run;
    float acc, waitAfter;
    bool paused;
    string loadError, loadInfo = "", idInput = "", jumpMsg = "";
    bool checking; int checkDone, checkTotal; string checkSummary = "";
    GUIStyle st;

    // ---------------- 시작과 반복 ----------------
    void Start()
    {
        EnsureLight();
        if (roomBackdrop) BuildBackdrop();
        Load();
        if (samples.Count > 0) pendingIndex = index;
        if (runCheckOnStart) StartCoroutine(CheckAll());
    }

    void Update()
    {
        if (pendingIndex >= 0)
        {
            Show(pendingIndex);
            pendingIndex = -1;
            return;
        }
        if (run == null) return;
        if (!run.done)
        {
            if (paused) return;
            // 화면 시간에 맞춰 0.01초짜리 물리 스텝을 진행 (playbackSpeed로 느리게 볼 수 있음)
            acc += Time.deltaTime * playbackSpeed;
            int guard = 0;
            while (acc >= fixedStep && !run.done && guard++ < 200)
            {
                StepOnce(run);
                acc -= fixedStep;
            }
            if (run.done) LogResult(run);
        }
        else if (autoLoop)
        {
            waitAfter += Time.deltaTime;
            if (waitAfter > 2f) pendingIndex = index;
        }
    }

    void OnDestroy()
    {
        if (run != null) Unload(run);
    }

    void Show(int i)
    {
        if (samples.Count == 0) return;
        index = Mathf.Clamp(i, 0, samples.Count - 1);
        if (run != null) Unload(run);
        run = Build(samples[index], true);
        if (setupCamera) FrameCamera(run);
        acc = 0f; waitAfter = 0f;
        idInput = samples[index].sampleId;
    }

    // ---------------- 불러오기 ----------------
    string Resolve(string p)
    {
        return Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(Application.dataPath, "..", p));
    }

    void Load()
    {
        samples = new List<Sample>();
        loadError = null;
        string path = Resolve(jsonlPath);
        if (!File.Exists(path)) { loadError = "파일이 없어요: " + path; Debug.LogError(loadError); return; }

        var all = new List<Sample>();
        int ln = 0;
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
        {
            ln++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try { all.Add(Parse(line)); }
            catch (Exception e) { Debug.LogError($"{ln}번째 줄을 읽지 못했어요: {e.Message}"); }
        }

        var pick = all;
        int missing = 0;
        if (!string.IsNullOrWhiteSpace(idListPath))
        {
            string idPath = Resolve(idListPath);
            if (!File.Exists(idPath)) { loadError = "ID 목록 파일이 없어요: " + idPath; Debug.LogError(loadError); return; }
            var byId = new Dictionary<string, Sample>();
            foreach (var s in all) byId[s.sampleId] = s;
            pick = new List<Sample>();
            foreach (var id in ReadIds(idPath))
            {
                if (byId.TryGetValue(id, out var s)) pick.Add(s);
                else { missing++; Debug.LogWarning("JSONL에 없는 sample_id: " + id); }
            }
        }
        int beforeFilter = pick.Count;
        if (onlyFilterPassed) pick = pick.FindAll(x => x.filterPassed);
        samples = pick;

        index = 0;
        if (!string.IsNullOrWhiteSpace(startSampleId))
        {
            int k = samples.FindIndex(x => x.sampleId == startSampleId.Trim());
            if (k >= 0) index = k;
        }
        loadInfo = $"전체 {all.Count}개 중 재생 목록 {samples.Count}개"
                 + (onlyFilterPassed ? $" (필터 미통과 {beforeFilter - samples.Count}개 제외)" : "")
                 + (missing > 0 ? $", 목록에 있지만 파일에 없는 ID {missing}개" : "");
        Debug.Log($"불러옴: {path} | {loadInfo}");
        if (samples.Count == 0) loadError = "재생할 샘플이 없어요. " + loadInfo;
    }

    static List<string> ReadIds(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        var ids = new List<string>();
        var seen = new HashSet<string>();
        int col = 0, from = 0;
        if (lines.Length > 0 && lines[0].Contains("sample_id"))
        {
            var head = lines[0].Split(',');
            col = Mathf.Max(0, Array.FindIndex(head, h => h.Trim().Trim('"') == "sample_id"));
            from = 1;
        }
        for (int i = from; i < lines.Length; i++)
        {
            var parts = lines[i].Split(',');
            if (col >= parts.Length) continue;
            string id = parts[col].Trim().Trim('"');
            if (id.Length > 0 && seen.Add(id)) ids.Add(id);
        }
        return ids;
    }

    static Sample Parse(string line)
    {
        var j = JObject.Parse(line);
        var s = new Sample { sceneId = (string)j["scene_id"], sampleId = (string)j["sample_id"] };
        s.group = s.sceneId.Substring(0, 2);
        foreach (var o in (JArray)j["scene"]["objects"])
        {
            s.objs.Add(new ObjSpec
            {
                name = (string)o["name"],
                size = V(o["size"]),
                mass = IsNull(o["mass"]) ? (float?)null : (float)o["mass"],
                pos = IsNull(o["position"]) ? (Vector3?)null : V(o["position"]),
                rot = IsNull(o["rotation"]) ? Vector3.zero : V(o["rotation"]),
            });
        }
        var a = j["action"];
        s.actionType = (string)a["action_type"];
        if (!IsNull(a["drop_pos"])) { s.dropPos = V(a["drop_pos"]); s.actionValue = s.dropPos.x; }
        if (!IsNull(a["drop_height"])) s.dropHeight = (float)a["drop_height"];
        if (!IsNull(a["release_height"])) s.actionValue = (float)a["release_height"];
        if (!IsNull(a["domino_gap"])) s.actionValue = (float)a["domino_gap"];
        var e = j["engine_result"];
        s.fileSuccess = (bool)e["is_success"];
        s.fileTilt = (float)e["max_tilt"];
        s.fileDisp = (float)e["displacement"];
        s.filterPassed = (bool)e["filter_passed"];
        s.fileFallen = IsNull(e["fallen_count"]) ? (int?)null : (int)e["fallen_count"];
        return s;
    }

    static bool IsNull(JToken t) { return t == null || t.Type == JTokenType.Null; }
    static Vector3 V(JToken t) { return new Vector3((float)t[0], (float)t[1], (float)t[2]); }

    // 생성기의 U()와 같은 방식으로 단위에 맞춤 (Mathf.Round(v / step) * step)
    static float Q(float v, float step) { return Mathf.Round(v / step) * step; }

    // ---------------- 장면 만들기 (PhysicsSampleGenerator와 같은 순서) ----------------
    Run Build(Sample s, bool visible)
    {
        var r = new Run { s = s, visible = visible };
        r.scene = SceneManager.CreateScene($"replay_{sceneCounter++}", new CreateSceneParameters(LocalPhysicsMode.Physics3D));
        r.phys = r.scene.GetPhysicsScene();

        // 바닥 (윗면 y=0)
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        g.transform.localScale = new Vector3(4f, 0.1f, 2f);
        g.transform.position = new Vector3(0.5f, -0.05f, 0f);
        SceneManager.MoveGameObjectToScene(g, r.scene);
        if (r.visible && roomBackdrop) g.GetComponent<Renderer>().enabled = false;   // 화면에서는 배경 바닥이 대신 보임
        else Look(r, g, cGround);
        r.statics.Add(g.GetComponent<Collider>()); r.staticNames.Add("ground");

        if (s.group == "st") BuildStack(r);
        else if (s.group == "dy") BuildRoll(r);
        else if (s.group == "dm") BuildDomino(r);
        else throw new Exception("알 수 없는 과제 그룹: " + s.sceneId);

        int n = r.bodies.Count;
        r.prev = new Vector3[n]; r.windowStart = new Vector3[n]; r.path = new float[n];
        for (int i = 0; i < n; i++) r.prev[i] = r.windowStart[i] = r.bodies[i].position;
        return r;
    }

    // 쌓기: SimStatic(상자 3개), SimTower(상자 4개 이상)와 같음. 아래부터 높이를 더해 가며 놓음
    void BuildStack(Run r)
    {
        var s = r.s;
        var order = new List<ObjSpec> { s.Get("bottom") };
        var mids = s.objs.FindAll(o => o.name == "middle" || o.name.StartsWith("middle_"));
        mids.Sort((a, b) => MidIndex(a.name).CompareTo(MidIndex(b.name)));
        order.AddRange(mids);
        order.Add(s.Get("top"));
        int n = order.Count;
        bool isTower = s.sceneId.StartsWith("st_n");   // 탑 생성기로 만든 쌓기 (상자 3개여도). 예전 3개짜리는 기본 계산 반복 횟수

        float topX = Q(s.dropPos.x, 0.01f);
        float dropH = Mathf.Max(0f, Q(s.dropHeight, 0.01f));
        r.starts = new Vector3[n];
        float baseY = 0f, xMin = float.MaxValue, xMax = float.MinValue;
        for (int i = 0; i < n; i++)
        {
            var o = order[i];
            bool isTop = i == n - 1;
            float w = Q(o.size.x, 0.01f), h = Q(o.size.y, 0.01f), m = Q(o.mass.Value, 0.1f);
            float x = i == 0 ? 0f : isTop ? topX : Q(o.pos.Value.x, 0.01f);
            Color col = i == 0 ? cBottom : isTop ? cTop : (i % 2 == 1 ? cMiddle : cMiddle2);
            var rb = Box(r, o.name, new Vector3(w, h, boxDepth), m, new Vector3(x, baseY + h / 2f + (isTop ? dropH : 0f), 0f), isTop, col);
            if (isTower) { rb.solverIterations = towerSolverIterations; rb.solverVelocityIterations = towerSolverVelocityIterations; }   // 생성기의 탑과 같은 값
            r.starts[i] = new Vector3(x, baseY + h / 2f, 0f);   // 맨 위 상자는 떨어진 뒤 놓여야 할 위치
            baseY += h;
            xMin = Mathf.Min(xMin, x - w / 2f);
            xMax = Mathf.Max(xMax, x + w / 2f);
        }
        r.totalSteps = Mathf.RoundToInt(simSeconds / fixedStep);
        r.landStep = Mathf.CeilToInt((Mathf.Sqrt(2f * dropH / Mathf.Abs(Physics.gravity.y)) + 0.05f) / fixedStep);

        r.xMin = xMin - 0.35f;
        r.xMax = xMax + 0.35f;
        r.yMax = baseY;
    }

    static int MidIndex(string name)
    {
        int k;
        return name.StartsWith("middle_") && int.TryParse(name.Substring(7), out k) ? k : 0;
    }

    // 굴리기: SimDynamic과 같음
    void BuildRoll(Run r)
    {
        var s = r.s;
        var ramp = s.Get("ramp"); var ball = s.Get("ball"); var blk = s.Get("block");
        float rampH = Q(rampLength * Mathf.Sin(-ramp.rot.z * Mathf.Deg2Rad), 0.01f);
        float ballM = Q(ball.mass.Value, 0.1f);
        float t = Q(blk.size.x, 0.01f), h = Q(blk.size.y, 0.01f), m = Q(blk.mass.Value, 0.1f);
        float dist = Q(blk.pos.Value.x - t / 2f, 0.01f);
        float releaseH = Q(s.actionValue, 0.01f);

        float theta = Mathf.Asin(Mathf.Clamp(rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), sn = Mathf.Sin(theta);
        Vector3 up = new Vector3(sn, c, 0f), down = new Vector3(c, -sn, 0f);
        Ramp(r, theta);

        // 공 중심 높이가 releaseH가 되도록 경사면 위에 놓음
        float along = (releaseH - ballRadius * c) / sn;
        r.ball = Ball(r, ballM, -down * along + up * ballRadius);

        r.measured = Box(r, "block", new Vector3(t, h, blockDepth), m, new Vector3(dist + t / 2f, h / 2f, 0f), true, cBlock);
        r.measuredStart = r.measured.position;
        r.dist = dist;
        r.totalSteps = Mathf.RoundToInt(simSeconds / fixedStep);

        r.xMin = -rampLength * c - 0.1f;
        r.xMax = dist + t + Mathf.Max(h, 0.2f) + 0.3f;
        r.yMax = Mathf.Max(rampH + 0.1f, h);
    }

    // 도미노: SimDomino와 같음
    void BuildDomino(Run r)
    {
        var s = r.s;
        var ramp = s.Get("ramp"); var ball = s.Get("ball");
        var dSpecs = s.objs.FindAll(o => o.name.StartsWith("domino_"));
        int n = dSpecs.Count;
        float rampH = Q(rampLength * Mathf.Sin(-ramp.rot.z * Mathf.Deg2Rad), 0.01f);
        float ballM = Q(ball.mass.Value, 0.1f);
        var t = new float[n]; var h = new float[n]; var m = new float[n];
        for (int i = 0; i < n; i++)
        {
            t[i] = Q(dSpecs[i].size.x, 0.01f);
            h[i] = Q(dSpecs[i].size.y, 0.01f);
            m[i] = Mathf.Max(0.01f, Q(dSpecs[i].mass.Value, 0.01f));
        }
        float dist = Q(dSpecs[0].pos.Value.x - t[0] / 2f, 0.01f);
        float gap = Q(s.actionValue, 0.01f);

        float theta = Mathf.Asin(Mathf.Clamp(rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), sn = Mathf.Sin(theta);
        Vector3 up = new Vector3(sn, c, 0f), down = new Vector3(c, -sn, 0f);
        Ramp(r, theta);

        // 공은 경사로 위쪽 끝 바로 아래에서 출발
        float along = rampLength - ballRadius - 0.01f;
        r.ball = Ball(r, ballM, -down * along + up * ballRadius);

        r.doms = new Rigidbody[n];
        float x = dist, hMax = 0f;
        for (int i = 0; i < n; i++)
        {
            r.doms[i] = Box(r, dSpecs[i].name, new Vector3(t[i], h[i], dominoDepth), m[i],
                            new Vector3(x + t[i] / 2f, h[i] / 2f, 0f), true, i == n - 1 ? cLast : cDomino);
            x += t[i] + gap;
            hMax = Mathf.Max(hMax, h[i]);
        }
        r.measured = r.doms[n - 1];
        r.measuredStart = r.measured.position;
        r.dist = dist;
        r.totalSteps = Mathf.RoundToInt(dominoSimSeconds / fixedStep);

        r.xMin = -rampLength * c - 0.1f;
        r.xMax = (x - gap) + h[n - 1] + 0.15f;
        r.yMax = Mathf.Max(rampH + 0.1f, hMax);
    }

    void Ramp(Run r, float theta)
    {
        float c = Mathf.Cos(theta), sn = Mathf.Sin(theta);
        Vector3 up = new Vector3(sn, c, 0f), down = new Vector3(c, -sn, 0f);
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, r.scene);
        Look(r, ramp, rampColor);
        r.statics.Add(ramp.GetComponent<Collider>()); r.staticNames.Add("ramp");
    }

    Rigidbody Ball(Run r, float mass, Vector3 pos)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        go.name = "ball";
        go.transform.localScale = Vector3.one * ballRadius * 2f;
        go.transform.position = pos;
        SceneManager.MoveGameObjectToScene(go, r.scene);
        Look(r, go, cBall);
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = mass;
        rb.maxAngularVelocity = 1000f;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        r.bodies.Add(rb); r.names.Add("ball"); r.cols.Add(go.GetComponent<Collider>());
        return rb;
    }

    Rigidbody Box(Run r, string name, Vector3 size, float mass, Vector3 pos, bool ccd, Color color)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        go.transform.localScale = size;
        go.transform.position = pos;
        SceneManager.MoveGameObjectToScene(go, r.scene);
        Look(r, go, color);
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = mass;
        if (ccd) rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
        r.bodies.Add(rb); r.names.Add(name); r.cols.Add(go.GetComponent<Collider>());
        return rb;
    }

    // 화면용이면 색을 칠하고, 전체 검사용이면 보이지 않게 (물리에는 영향 없음)
    static void Look(Run r, GameObject go, Color color)
    {
        var rend = go.GetComponent<Renderer>();
        if (!r.visible) { rend.enabled = false; return; }
        var mat = rend.material;
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
    }

    static void Unload(Run r)
    {
        if (r.scene.IsValid() && r.scene.isLoaded) SceneManager.UnloadSceneAsync(r.scene);
    }

    // ---------------- 한 스텝 진행과 측정 (생성기와 같음) ----------------
    void StepOnce(Run r)
    {
        if (r.done) return;
        int k = r.step;
        r.phys.Simulate(fixedStep);

        if (r.s.group == "st")
        {
            // 착지 예상 시간 + 0.05초 뒤부터 측정
            if (k >= r.landStep)
                for (int i = 0; i < r.bodies.Count; i++)
                {
                    r.maxDisp = Mathf.Max(r.maxDisp, Vector3.Distance(r.bodies[i].position, r.starts[i]));
                    r.maxTilt = Mathf.Max(r.maxTilt, Vector3.Angle(r.bodies[i].transform.up, Vector3.up));
                }
        }
        else
        {
            if (r.ball.position.x + ballRadius >= r.dist - 0.005f) r.contact = true;
            r.maxTilt = Mathf.Max(r.maxTilt, Vector3.Angle(r.measured.transform.up, Vector3.up));
            r.maxDisp = Mathf.Max(r.maxDisp, Vector3.Distance(r.measured.position, r.measuredStart));
        }

        Watch(r, k);
        r.step++;
        if (r.step >= r.totalSteps) Finish(r);
    }

    void Finish(Run r)
    {
        r.done = true;
        if (r.s.group == "st")
        {
            r.success = r.maxDisp <= collapseDisp;
        }
        else
        {
            if (r.s.group == "dm")
            {
                r.fallen = 0;
                foreach (var d in r.doms)
                    if (Vector3.Angle(d.transform.up, Vector3.up) > toppleDeg) r.fallen++;
            }
            float finalTilt = Vector3.Angle(r.measured.transform.up, Vector3.up);
            r.success = r.contact && finalTilt > toppleDeg;
        }

        for (int i = 0; i < r.bodies.Count; i++)
        {
            if (r.bodies[i] == r.ball) continue;
            float net = Vector3.Distance(r.bodies[i].position, r.windowStart[i]);
            if (r.path[i] > jitterPath && net < jitterNet) r.jitter.Add(r.names[i]);
        }
        r.verdict = Verdict(r);
    }

    // 이상 후보 기록 (물리에는 영향 없음)
    void Watch(Run r, int k)
    {
        int windowFrom = r.totalSteps - Mathf.RoundToInt(1f / fixedStep);
        for (int i = 0; i < r.bodies.Count; i++)
        {
            var b = r.bodies[i];
            bool isBall = b == r.ball;
            Vector3 p = b.position;

            float vy = b.linearVelocity.y;
            if ((!isBall || p.x > 0.05f) && vy > r.maxUp) { r.maxUp = vy; r.upName = r.names[i]; }

            if (!isBall)
            {
                if (k == windowFrom) r.windowStart[i] = p;
                else if (k > windowFrom) r.path[i] += Vector3.Distance(p, r.prev[i]);
            }
            r.prev[i] = p;

            var ci = r.cols[i];
            for (int j = i + 1; j < r.bodies.Count; j++) Overlap(r, ci, r.cols[j], r.names[i], r.names[j]);
            for (int j = 0; j < r.statics.Count; j++) Overlap(r, ci, r.statics[j], r.names[i], r.staticNames[j]);
        }
    }

    static void Overlap(Run r, Collider a, Collider b, string na, string nb)
    {
        if (Physics.ComputePenetration(a, a.transform.position, a.transform.rotation,
                                       b, b.transform.position, b.transform.rotation, out _, out float d)
            && d > r.maxOverlap)
        {
            r.maxOverlap = d;
            r.overlapPair = na + "-" + nb;
        }
    }

    static int Verdict(Run r)
    {
        var s = r.s;
        if (r.success != s.fileSuccess) return 2;
        bool fallenSame = !s.fileFallen.HasValue || s.fileFallen.Value == r.fallen;
        bool close = Mathf.Abs(r.maxTilt - s.fileTilt) <= tiltTol && Mathf.Abs(r.maxDisp - s.fileDisp) <= dispTol;
        return fallenSame && close ? 0 : 1;
    }

    List<string> Flags(Run r)
    {
        var f = new List<string>();
        if (r.maxUp > bounceSpeed) f.Add($"튀어 오름({r.upName} {r.maxUp:0.00} m/s)");
        if (r.jitter.Count > 0) f.Add("계속 떨림(" + string.Join(", ", r.jitter) + ")");
        if (r.maxOverlap > overlapDepth) f.Add($"겹침({r.overlapPair} {r.maxOverlap * 100f:0.0} cm)");
        return f;
    }

    void LogResult(Run r)
    {
        var s = r.s;
        var flags = Flags(r);
        string msg = $"[{s.sampleId}] 재생 {ResultText(s.group, r.success, r.maxTilt, r.maxDisp, r.fallen, r.s, r.contact)} | "
                   + $"파일 {ResultText(s.group, s.fileSuccess, s.fileTilt, s.fileDisp, s.fileFallen ?? -1, r.s, true)} | "
                   + VerdictText(r.verdict, false)
                   + (flags.Count > 0 ? " | 이상 후보: " + string.Join(", ", flags) : "");
        if (r.verdict == 2) Debug.LogWarning(msg); else Debug.Log(msg);
    }

    // ---------------- 전체 검사 ----------------
    IEnumerator CheckAll()
    {
        if (checking || samples.Count == 0) yield break;
        checking = true; checkDone = 0; checkTotal = samples.Count; checkSummary = "";
        var list = new List<Sample>(samples);
        var sb = new StringBuilder();
        sb.AppendLine("sample_id,group,filter_passed,file_success,replay_success,success_same,"
                    + "file_max_tilt,replay_max_tilt,d_max_tilt,file_displacement,replay_displacement,d_displacement,"
                    + "file_fallen,replay_fallen,verdict,flag_bounce,flag_jitter,flag_overlap,max_up_speed,max_overlap_cm,overlap_pair,jitter_bodies");
        int same = 0, close = 0, diff = 0, flagged = 0;
        var diffIds = new List<string>();
        float t0 = Time.realtimeSinceStartup;

        foreach (var s in list)
        {
            Run r = null;
            try
            {
                r = Build(s, false);
                while (!r.done) StepOnce(r);
            }
            catch (Exception e)
            {
                Debug.LogError($"[{s.sampleId}] 검사 중 오류: {e.Message}");
            }
            if (r != null)
            {
                Unload(r);
                if (r.done)
                {
                    if (r.verdict == 0) same++; else if (r.verdict == 1) close++; else { diff++; diffIds.Add(s.sampleId); }
                    bool fb = r.maxUp > bounceSpeed, fj = r.jitter.Count > 0, fo = r.maxOverlap > overlapDepth;
                    if (fb || fj || fo) flagged++;
                    sb.AppendLine(string.Join(",", new[]
                    {
                        s.sampleId, s.group, B(s.filterPassed), B(s.fileSuccess), B(r.success), B(r.success == s.fileSuccess),
                        N(s.fileTilt), N(r.maxTilt), N(r.maxTilt - s.fileTilt),
                        N(s.fileDisp), N(r.maxDisp), N(r.maxDisp - s.fileDisp),
                        s.fileFallen.HasValue ? s.fileFallen.Value.ToString() : "", r.fallen >= 0 ? r.fallen.ToString() : "",
                        r.verdict == 0 ? "same" : r.verdict == 1 ? "close" : "diff",
                        B(fb), B(fj), B(fo), N(r.maxUp), N(r.maxOverlap * 100f), r.overlapPair, string.Join(" ", r.jitter),
                    }));
                }
            }
            checkDone++;
            if (checkDone % samplesPerFrame == 0) yield return null;
        }

        string outPath = Resolve($"replay_check_{Path.GetFileNameWithoutExtension(jsonlPath)}.csv");
        File.WriteAllText(outPath, sb.ToString(), new UTF8Encoding(true));
        checkSummary = $"전체 검사 끝 ({Time.realtimeSinceStartup - t0:0.0}초): {list.Count}개 중 일치 {same}, "
                     + $"결과 같음(수치 차이) {close}, 불일치 {diff}, 이상 후보 {flagged}";
        Debug.Log(checkSummary + " | 저장: " + outPath + (diffIds.Count > 0 ? " | 불일치: " + string.Join(" ", diffIds) : ""));
        checking = false;
    }

    static string B(bool b) { return b ? "true" : "false"; }
    static string N(float v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }

    // ---------------- 화면 ----------------
    void EnsureLight()
    {
        if (FindObjectsByType<Light>(FindObjectsSortMode.None).Length > 0) return;
        var go = new GameObject("ReplayLight");
        var l = go.AddComponent<Light>();
        l.type = LightType.Directional;
        go.transform.rotation = Quaternion.Euler(40f, -30f, 0f);
    }

    // 규칙형 방과 같은 바닥과 뒷벽. 메인 씬에 만들어서 계산용 물리 씬과는 부딪히지 않음 (콜라이더도 지움)
    void BuildBackdrop()
    {
        var root = new GameObject("RoomBackdrop");
        var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        floor.name = "backdrop_floor";
        floor.transform.SetParent(root.transform);
        floor.transform.localScale = new Vector3(20f, 0.1f, 8f);
        floor.transform.position = new Vector3(0.5f, -0.05f, wallZ - 4f);   // 윗면이 y=0으로 계산용 바닥과 같은 높이
        Destroy(floor.GetComponent<Collider>());
        Skin(floor, floorMaterial, cRoomFloor);

        var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
        wall.name = "backdrop_wall";
        wall.transform.SetParent(root.transform);
        wall.transform.localScale = new Vector3(20f, 2f, 0.2f);            // 규칙형 방 벽과 같은 높이 2m
        wall.transform.position = new Vector3(0.5f, 1f, wallZ + 0.1f);
        Destroy(wall.GetComponent<Collider>());
        Skin(wall, wallMaterial, wallColor);

        // 규칙형 방처럼 부드러운 그림자
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None))
            if (l.type == LightType.Directional) l.shadowStrength = 0.35f;
    }

    static void Skin(GameObject go, Material mat, Color fallback)
    {
        var rend = go.GetComponent<Renderer>();
        if (mat != null) { rend.sharedMaterial = mat; return; }
        var m = rend.material;
        if (m.HasProperty("_Color")) m.SetColor("_Color", fallback);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", fallback);
    }

    void FrameCamera(Run r)
    {
        var cam = Camera.main;
        if (cam == null)
        {
            var go = new GameObject("ReplayCamera");
            go.tag = "MainCamera";
            cam = go.AddComponent<Camera>();
        }
        cam.nearClipPlane = 0.01f;
        cam.fieldOfView = 40f;
        if (roomBackdrop) { cam.clearFlags = CameraClearFlags.SolidColor; cam.backgroundColor = wallMaterial != null ? cRoomWall : wallColor; }   // 하늘 대신 벽색
        // 위쪽은 안내 글이 가리니 여유를 두고, 바닥이 화면 아래쪽에 오게
        float halfW = (r.xMax - r.xMin) / 2f;
        float halfH = Mathf.Max(halfW / Mathf.Max(cam.aspect, 0.1f), (r.yMax + 0.1f) / 1.3f);
        float d = halfH / Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        // 화면 가운데에 올 점을 정하고, 그 점을 cameraPitch만큼 내려다보도록 같은 거리 d만큼 뒤로 뺌
        // 물체 앞면(z = -0.15)을 기준으로 맞춤. 가까운 면이 더 크게 보여서 z = 0 기준이면 경사로 끝이 잘렸음
        var target = new Vector3((r.xMin + r.xMax) / 2f, halfH - 0.08f, -0.15f);
        var rot = Quaternion.Euler(cameraPitch, 0f, 0f);
        cam.transform.rotation = rot;
        cam.transform.position = target - rot * Vector3.forward * d;
    }

    static string GroupName(string g)
    {
        return g == "st" ? "쌓기 (계산형)" : g == "dy" ? "굴리기 (충돌형)" : g == "dm" ? "도미노 (충돌형)" : g;
    }

    static string ActionText(Sample s)
    {
        if (s.group == "st") return $"행동: 맨 위 상자 중심 x = {s.actionValue:0.00} m" + (s.dropHeight > 0f ? $", 낙하 높이 {s.dropHeight:0.00} m" : "");
        if (s.group == "dy") return $"행동: 공 중심 높이 {s.actionValue:0.00} m";
        int n = s.objs.FindAll(o => o.name.StartsWith("domino_")).Count;
        return $"행동: 도미노 간격 {s.actionValue:0.00} m (도미노 {n}개, 주황이 마지막)";
    }

    static string Outcome(string g, bool success, bool contact)
    {
        if (g == "st") return success ? "버팀" : "무너짐";
        if (!contact) return "공이 닿지 않음";
        if (g == "dy") return success ? "넘어짐" : "버팀";
        return success ? "마지막까지 넘어짐" : "중간에 멈춤";
    }

    static string ResultText(string g, bool success, float tilt, float disp, int fallen, Sample s, bool contact)
    {
        string t = $"{Outcome(g, success, contact)} (is_success {B(success)}), max_tilt {tilt:0.00}°, displacement {disp:0.000} m";
        if (g == "dm" && fallen >= 0) t += $", 넘어진 도미노 {fallen}/{s.objs.FindAll(o => o.name.StartsWith("domino_")).Count}";
        return t;
    }

    static string VerdictText(int v, bool rich)
    {
        string t = v == 0 ? "파일과 일치" : v == 1 ? "결과 같음(수치 차이)" : v == 2 ? "결과 불일치" : "";
        if (!rich) return t;
        string col = v == 0 ? "#7CFC9A" : v == 1 ? "#FFD166" : "#FF7B7B";
        return $"<color={col}><b>{t}</b></color>";
    }

    void MakeStyles()
    {
        st = new GUIStyle(GUI.skin.label) { richText = true, fontSize = 14, wordWrap = false };
        if (font != null) st.font = font;
    }

    void OnGUI()
    {
        GUI.matrix = Matrix4x4.Scale(new Vector3(uiScale, uiScale, 1f));
        if (st == null) MakeStyles();
        if (samples.Count == 0 || run == null)
        {
            GUI.Box(new Rect(5, 5, 900, 34), GUIContent.none);
            GUI.Label(new Rect(15, 10, 880, 24), loadError ?? "불러오는 중", st);
            return;
        }
        HandleKeys();
        if (!showUI) return;

        var s = run.s;
        float x = 15, y = 10, w = 960, lh = 22;
        GUI.Box(new Rect(5, 5, w + 20, lh * 8 + 72), GUIContent.none);

        GUI.Label(new Rect(x, y, w, lh),
            $"<b>{s.sampleId}</b>   ({index + 1}/{samples.Count})   {GroupName(s.group)}   필터 {(s.filterPassed ? "통과" : "<color=#FF7B7B>미통과</color>")}", st); y += lh;
        GUI.Label(new Rect(x, y, w, lh), ActionText(s), st); y += lh;
        GUI.Label(new Rect(x, y, w, lh),
            $"t = {run.step * fixedStep:0.00} / {run.totalSteps * fixedStep:0.00} s   속도 x{playbackSpeed:0.00}" + (paused ? "   [일시정지]" : "") + (run.done ? "   [끝]" : ""), st); y += lh;
        GUI.Label(new Rect(x, y, w, lh), "파일:  " + ResultText(s.group, s.fileSuccess, s.fileTilt, s.fileDisp, s.fileFallen ?? -1, s, true), st); y += lh;
        GUI.Label(new Rect(x, y, w, lh), "재생:  " + (run.done
            ? ResultText(s.group, run.success, run.maxTilt, run.maxDisp, run.fallen, s, run.contact)
            : $"진행 중, max_tilt {run.maxTilt:0.00}°, displacement {run.maxDisp:0.000} m"), st); y += lh;
        if (run.done)
        {
            GUI.Label(new Rect(x, y, w, lh), "비교:  " + VerdictText(run.verdict, true)
                + (run.verdict == 1 ? $"   (max_tilt 차이 {run.maxTilt - s.fileTilt:+0.000;-0.000}°, displacement 차이 {run.maxDisp - s.fileDisp:+0.0000;-0.0000} m)" : ""), st);
            y += lh;
            var flags = Flags(run);
            GUI.Label(new Rect(x, y, w, lh), "이상 후보 (참고용):  " + (flags.Count == 0 ? "없음" : "<color=#FFD166>" + string.Join(", ", flags) + "</color>"), st);
        }
        y = 10 + lh * 7;

        // 버튼 줄
        float bx = x, by = y + 4, bh = 26;
        if (GUI.Button(new Rect(bx, by, 70, bh), "◀ 이전")) Go(index - 1); bx += 75;
        if (GUI.Button(new Rect(bx, by, 70, bh), "다시")) pendingIndex = index; bx += 75;
        if (GUI.Button(new Rect(bx, by, 70, bh), "다음 ▶")) Go(index + 1); bx += 75;
        if (GUI.Button(new Rect(bx, by, 80, bh), paused ? "계속" : "일시정지")) paused = !paused; bx += 95;
        if (GUI.Button(new Rect(bx, by, 50, bh), "x1")) playbackSpeed = 1f; bx += 55;
        if (GUI.Button(new Rect(bx, by, 50, bh), "x0.5")) playbackSpeed = 0.5f; bx += 55;
        if (GUI.Button(new Rect(bx, by, 50, bh), "x0.25")) playbackSpeed = 0.25f; bx += 55;
        if (GUI.Button(new Rect(bx, by, 50, bh), "x0.1")) playbackSpeed = 0.1f; bx += 65;
        GUI.SetNextControlName("idField");
        idInput = GUI.TextField(new Rect(bx, by, 140, bh), idInput ?? ""); bx += 145;
        if (GUI.Button(new Rect(bx, by, 50, bh), "이동")) Jump(); bx += 65;
        GUI.enabled = !checking;
        if (GUI.Button(new Rect(bx, by, 90, bh), "전체 검사")) StartCoroutine(CheckAll());
        GUI.enabled = true;

        // 마지막 줄: 불러온 정보, 이동 메시지, 전체 검사 진행
        by += bh + 6;
        string info = checking ? $"전체 검사 중 {checkDone}/{checkTotal}" : (checkSummary.Length > 0 ? checkSummary : loadInfo);
        if (jumpMsg.Length > 0) info = jumpMsg + "   " + info;
        GUI.Label(new Rect(x, by, w, lh), "<size=12>" + info + "   (← → 이동, Space 일시정지, R 다시, H 안내 창 숨기기)</size>", st);
    }

    void HandleKeys()
    {
        var e = Event.current;
        if (e.type != EventType.KeyDown) return;
        if (GUI.GetNameOfFocusedControl() == "idField")
        {
            if (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) { Jump(); GUI.FocusControl(null); e.Use(); }
            return;
        }
        switch (e.keyCode)
        {
            case KeyCode.RightArrow: Go(index + 1); e.Use(); break;
            case KeyCode.LeftArrow: Go(index - 1); e.Use(); break;
            case KeyCode.Space: paused = !paused; e.Use(); break;
            case KeyCode.R: pendingIndex = index; e.Use(); break;
            case KeyCode.H: showUI = !showUI; e.Use(); break;
        }
    }

    void Go(int i)
    {
        jumpMsg = "";
        pendingIndex = Mathf.Clamp(i, 0, samples.Count - 1);
    }

    void Jump()
    {
        string id = (idInput ?? "").Trim();
        int k = samples.FindIndex(x => x.sampleId == id);
        if (k >= 0) { jumpMsg = ""; pendingIndex = k; return; }
        jumpMsg = $"<color=#FF7B7B>{id}는 재생 목록에 없어요</color>"
                + (onlyFilterPassed ? " (필터 미통과 샘플이면 onlyFilterPassed를 끄고 다시 Play)" : "");
    }
}
