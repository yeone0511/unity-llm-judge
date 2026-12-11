// ==================== 버전 기록 ====================
// v3.2 (2026-10-25): 데모 연출만 추가 (판정·상태 코드는 그대로), 목표 고리·아는 범위(방 밝기) 포함
//                    HUD step 시작/결과 분리, step 사이 멈춤(stepPause), 이동 경로 선, 오라클·실패 색,
//                    validate 결과를 HUD 선택지 목록으로, 라벨·상태 정보 제공(DemoLabels, DemoStatus)
// v3.1 (2026-10-14): step 메시지의 count_step 지원 (false면 step 수에 안 셈, 오라클 개입용)
//                    reset에서 처음부터 들고 시작하는 물건(agent.holding, 물건의 held) 반영
//                    틈 있는 장애물은 실제 틈 폭 측정(MeasureGap)으로 판정 (gapUsesMeasurement)
// v3 (2026-10-12): 형식 문서 v3 반영
//     - 판정 우선순위 3-9 그대로 (0단계 invalid_action → 행동별 순서)
//     - MoveTo: 같은 방 가구·서랍·문 / 문으로 바로 이어진 방만. 물건·장애물·지금 방은 invalid_action
//     - path_blocked: NavMesh 경로 계산 (방 밖으로 돌아가는 경로는 막힌 것으로 봄)
//     - too_big: 문은 BoxCast(충돌 검사), 서랍은 실제 입구 크기, 장애물 틈은 값 비교(TODO)
//     - useGeometry 스위치: 끄면 경로·크기를 값 비교(구역·폭)로 판정 / 켜면 두 결과가 다를 때 경고
//     - PickUp: too_far → container_closed → hand_full → too_heavy
//     - Put: 들고 있지 않은 물건 → hand_empty
//     - observation v3 (agent, 속성 공개, 닫힌 서랍 안 물건도 보임, visited_rooms) / full_state v3
//     - reset: 과제에 적힌 물건만 사용 (없으면 프리팹으로 생성, 과제에 없는 물건은 숨김)
//     - 연출 대기열: 판정은 즉시, 화면은 "도착 → 다음 행동" 순서로 재생
// v2 (2026-10-10): Check/Apply 분리 + validate 추가
// v1 (2026-10-05): 약속 문서 v2 반영
// v0: 약속 문서 v1 기준 — 뼈대 + EnvServer 연결, 행동 규칙 5개
// ==================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.AI;

/// <summary>판정 결과. 상태를 바꾸지 않고 "되는지 안 되는지"만 담는다.</summary>
public struct Verdict
{
    public bool success;
    public string failReason;
    public string message;

    public static Verdict Ok(string message)
        => new Verdict { success = true, failReason = null, message = message };

    public static Verdict No(string failReason, string message)
        => new Verdict { success = false, failReason = failReason, message = message };
}

/// <summary>
/// 환경 관리자. mock의 MockUnityEnvironment 클래스에 해당한다.
///   CheckXxx : 판정만 한다. 상태를 절대 바꾸지 않는다.
///   ApplyXxx : 상태만 바꾼다. 판정은 이미 통과했다고 가정한다.
///   HandleStep = Check → 통과하면 Apply / HandleValidate = Check만
/// </summary>
public class EnvManager : MonoBehaviour
{
    [Header("규칙 설정")]
    public bool showLock = true;             // observation에 잠긴 문을 "locked"로 표시
    public bool requireNear = true;          // 거리 제약 (too_far)
    public int maxHold = 2;                  // 손 최대 개수 (hand_full)
    public int defaultMaxSteps = 30;         // task에 max_steps가 없을 때
    public float defaultCarryLimit = 10f;    // task agent에 carry_limit이 없을 때

    [Header("판정 방식")]
    [Tooltip("켜면 경로·크기를 Unity 공간 계산(NavMesh, BoxCast)으로, 끄면 값 비교(구역·폭)로 판정")]
    public bool useGeometry = true;
    [Tooltip("공간 계산 결과와 값 비교 결과가 다르면 콘솔에 경고 (씬 배치 확인용)")]
    public bool logGeometryMismatch = true;
    [Tooltip("켜면 틈(gap>0) 있는 장애물은 NavMesh 대신 씬에서 잰 실제 틈 폭으로 판정 (좁은 틈은 NavMesh가 길을 끊는 문제 대응)")]
    public bool gapUsesMeasurement = true;

    [Header("템플릿 (프리팹 이름 = template 이름: three_rooms_1, three_rooms_2 …)")]
    [Tooltip("비워두면 씬에 있는 것을 그대로 사용 (예전 방식)")]
    public List<GameObject> templatePrefabs = new List<GameObject>();
    public Transform templateParent;          // 비워두면 맨 위에 생성
    [Tooltip("템플릿 안의 'CameraPoint' 위치·각도로 메인 카메라를 옮김")]
    public bool moveCameraToTemplate = true;

    [Header("물건 프리팹 (프리팹 이름 = 종류: key, apple, mug, box)")]
    public List<GameObject> itemPrefabs = new List<GameObject>();
    public Transform itemsParent;            // 비워두면 씬의 "Items"를 찾음

    [Header("연출 (판정과 무관)")]
    public bool showMovement = true;         // 데이터 대량 수집할 땐 꺼서 빠르게
    public Transform handPoint;              // 비워두면 에이전트 앞에 자동으로 만듦
    public DemoHUD hud;                      // 비워두면 씬에서 자동으로 찾음 (없어도 됨)
    [Tooltip("문 색으로 상태 표시: 잠김 빨강 / 닫힘 노랑 / 열림 초록")]
    public bool colorDoors = true;
    public Color doorLockedColor = new Color(0.85f, 0.25f, 0.25f);
    public Color doorClosedColor = new Color(0.95f, 0.80f, 0.25f);
    public Color doorOpenColor   = new Color(0.35f, 0.80f, 0.40f);
    [Tooltip("영상용: step 결과를 보여 준 뒤 다음 step까지 멈추는 시간(초)")]
    public float stepPause = 0.8f;
    [Tooltip("이동하는 동안 경로를 선으로 표시")]
    public bool showPath = true;
    public Color pathColor   = new Color(0.00f, 0.90f, 1.00f);   // 시안: 경로·목표 표시 전용
    public Color oracleTint  = new Color(0.61f, 0.36f, 0.90f);   // 보라: 오라클이 행동하는 동안
    public Color failTint    = new Color(0.90f, 0.22f, 0.27f);   // 빨강: 실패 순간 깜빡임
    [Tooltip("목표 물건 주위에 깜빡이는 고리 표시")]
    public bool showGoalRing = true;
    [Tooltip("에이전트가 아는 범위 표시 (observation과 같은 기준): 지금 방 밝게 / 가 본 방 살짝 어둡게 / 안 가 본 방 어둡게")]
    public bool showKnowledge = true;
    public Color unknownRoomShade = new Color(0.18f, 0.21f, 0.26f);

    // ---------------- 상태 ----------------
    readonly Dictionary<string, EnvObject> objects = new Dictionary<string, EnvObject>();   // 지금 과제에서 쓰는 것
    readonly Dictionary<string, EnvObject> allItems = new Dictionary<string, EnvObject>();  // 씬의 들 수 있는 물건 전부 (숨긴 것 포함)
    readonly HashSet<string> rooms = new HashSet<string>();
    readonly HashSet<string> visited = new HashSet<string>();
    readonly Dictionary<string, Bounds> roomBounds = new Dictionary<string, Bounds>();
    AgentState agent;
    NavMeshAgent navAgent;
    Vector3 agentHomePos;
    GameObject currentTemplate;
    string currentTemplateName;

    /// <summary>템플릿 물건(문·서랍·가구·장애물)의 씬 기본값</summary>
    class ObjDefault
    {
        public float width, gap;
        public int zone;
        public int[] connectZones, between;
        public string label;
        public Vector3 pos;      // 처음 위치 (문이 열려 움직여도 판정은 이 위치 기준)
    }
    readonly Dictionary<string, ObjDefault> defaults = new Dictionary<string, ObjDefault>();

    static readonly HashSet<string> ReservedKeys = new HashSet<string>
        { "template", "level", "seed", "instruction", "goal", "max_steps", "agent" };

    string instruction = "";
    JObject goal = new JObject();
    JToken taskTemplate, taskLevel, taskSeed;   // full_state에 그대로 돌려줄 과제 정보
    int maxSteps;
    int stepCount;
    bool done;

    // 연출 대기열: 판정은 즉시 끝내고, 화면은 순서대로 재생
    readonly Queue<Action> visualQueue = new Queue<Action>();
    bool waitingArrival;
    float walkStartTime;
    float holdUntil;                 // 연출: step 사이 멈춤
    float tintUntil;                 // 연출: 실패 깜빡임 끝나는 시각
    LineRenderer pathLine;           // 연출: 이동 경로 선
    readonly HashSet<string> goalIds = new HashSet<string>();   // 연출: 지시문의 목표 물건·위치
    readonly Dictionary<string, LineRenderer> goalRings = new Dictionary<string, LineRenderer>();
    readonly Dictionary<Renderer, Color> floorBase = new Dictionary<Renderer, Color>();   // 바닥 원래 색

    // =========================================================
    // 0. 시작
    // =========================================================
    void Awake()
    {
        maxSteps = defaultMaxSteps;
        PickInitialTemplate();
        ResetNavMeshData();
        CollectObjects();
        MoveCameraToTemplate();
        if (agent != null) navAgent = agent.GetComponent<NavMeshAgent>();
        if (itemsParent == null)
        {
            var go = GameObject.Find("Items");
            if (go != null) itemsParent = go.transform;
        }
        if (hud == null) hud = FindFirstObjectByType<DemoHUD>();
        if (agent != null && handPoint == null)
        {
            var h = new GameObject("Hand").transform;
            h.SetParent(agent.transform, false);
            h.localPosition = new Vector3(0f, 0.1f, 0.6f);   // 몸 정면, 팔 끝 사이
            handPoint = h;
        }
    }

    // ---------------- 템플릿 ----------------

    /// <summary>시작할 때 쓸 템플릿: 씬에 이미 놓인 템플릿이 있으면 그것, 없으면 목록의 첫 번째를 생성</summary>
    void PickInitialTemplate()
    {
        if (templatePrefabs.Count == 0) return;   // 예전 방식 (씬에 있는 것 그대로)

        foreach (var p in templatePrefabs)
        {
            if (p == null) continue;
            var go = GameObject.Find(p.name);
            if (go == null) continue;
            if (currentTemplate == null) { currentTemplate = go; currentTemplateName = p.name; }
            else go.SetActive(false);   // 씬에 템플릿이 여러 개 켜져 있으면 하나만 남김
        }
        if (currentTemplate == null && templatePrefabs[0] != null)
        {
            currentTemplate = Instantiate(templatePrefabs[0], templateParent);
            currentTemplate.name = templatePrefabs[0].name;
            currentTemplateName = currentTemplate.name;
        }
    }

    /// <summary>다른 템플릿으로 세트장 교체. 실패하면 false</summary>
    bool SwitchTemplate(string name)
    {
        if (name == currentTemplateName) return true;
        var prefab = templatePrefabs.FirstOrDefault(p => p != null && p.name == name);
        if (prefab == null) return false;

        // 서랍 칸 안에 들어간 물건이 세트장과 같이 지워지지 않게 먼저 빼둠
        foreach (var it in allItems.Values)
            if (it != null && itemsParent != null) it.transform.SetParent(itemsParent, true);

        if (currentTemplate != null)
        {
            currentTemplate.SetActive(false);   // 이번 프레임부터 안 보이고 NavMesh도 빠짐
            Destroy(currentTemplate);
        }
        currentTemplate = Instantiate(prefab, templateParent);
        currentTemplate.name = name;
        currentTemplateName = name;

        ResetNavMeshData();
        CollectObjects();
        MoveCameraToTemplate();
        Debug.Log($"[EnvManager] 템플릿 전환: {name}");
        return true;
    }

    /// <summary>
    /// 깔려 있는 길(NavMesh)을 전부 지우고 지금 템플릿의 길만 다시 깐다.
    /// 씬에 남은 옛날 길이나 이전 템플릿 길이 섞여서 경로 판정이 틀어지는 것 방지
    /// </summary>
    void ResetNavMeshData()
    {
        if (templatePrefabs.Count == 0 || currentTemplate == null) return;   // 예전 방식이면 건드리지 않음
        NavMesh.RemoveAllNavMeshData();
        foreach (var s in currentTemplate.GetComponentsInChildren<Unity.AI.Navigation.NavMeshSurface>())
        {
            if (!s.isActiveAndEnabled) continue;
            s.RemoveData();
            s.AddData();
        }
    }

    void MoveCameraToTemplate()
    {
        if (!moveCameraToTemplate || currentTemplate == null || Camera.main == null) return;
        var cp = currentTemplate.transform.Find("CameraPoint");
        if (cp == null) return;
        Camera.main.transform.SetPositionAndRotation(cp.position, cp.rotation);
    }

    /// <summary>씬의 EnvObject와 AgentState를 등록하고 방 목록을 만든다</summary>
    void CollectObjects()
    {
        objects.Clear();

        // 템플릿 물건 (문·서랍·가구·장애물): 지금 템플릿 안의 것만 / 템플릿 미사용이면 씬 전체
        IEnumerable<EnvObject> places = currentTemplate != null
            ? currentTemplate.GetComponentsInChildren<EnvObject>(true).Where(o => !IsItem(o))
            : FindObjectsByType<EnvObject>(FindObjectsSortMode.None).Where(o => !IsItem(o));
        foreach (var o in places)
        {
            if (objects.ContainsKey(o.Id))
                Debug.LogWarning($"[EnvManager] 중복된 ID가 있습니다: {o.Id}");
            objects[o.Id] = o;
        }

        // 들 수 있는 물건: 템플릿과 상관없이 계속 유지 (숨긴 것 포함)
        foreach (var o in FindObjectsByType<EnvObject>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!IsItem(o)) continue;
            if (!allItems.ContainsKey(o.Id)) allItems[o.Id] = o;
            if (o.gameObject.activeInHierarchy) objects[o.Id] = o;
        }

        agent = FindFirstObjectByType<AgentState>();
        if (agent == null)
            Debug.LogWarning("[EnvManager] AgentState를 찾을 수 없습니다.");

        rooms.Clear();
        foreach (var o in objects.Values)
        {
            if (IsItem(o)) continue;   // 방 목록은 템플릿 물건 기준
            if (!string.IsNullOrEmpty(o.room)) rooms.Add(o.room);
            if (o.kind == EnvObject.Kind.Door && o.connects != null)
                foreach (var r in o.connects) if (!string.IsNullOrEmpty(r)) rooms.Add(r);
        }

        SaveDefaults();
        roomBounds.Clear();
        Debug.Log($"[EnvManager] 등록 {objects.Count}개: {string.Join(", ", objects.Keys)} / 방: {string.Join(", ", rooms)}");
    }

    void SaveDefaults()
    {
        defaults.Clear();
        foreach (var o in objects.Values)
        {
            if (IsItem(o)) continue;
            defaults[o.Id] = new ObjDefault
            {
                width = o.width, gap = o.gap, zone = o.zone, label = o.label,
                connectZones = o.connectZones != null ? (int[])o.connectZones.Clone() : new int[0],
                between = o.between != null ? (int[])o.between.Clone() : new int[0],
                pos = o.transform.position
            };
        }
        if (agent != null) agentHomePos = agent.transform.position;
    }

    // =========================================================
    // 1. 과제 시작 (reset)
    // =========================================================
    public JObject HandleReset(JObject task)
    {
        // 0) 템플릿 전환 (task의 template이 지금과 다르면)
        string tName = (string)task?["template"];
        if (templatePrefabs.Count > 0 && !string.IsNullOrEmpty(tName) && tName != currentTemplateName)
        {
            if (!SwitchTemplate(tName))
                return new JObject
                {
                    ["success"] = false,
                    ["fail_reason"] = "invalid_template",
                    ["message"] = $"알 수 없는 template: {tName} (EnvManager의 Template Prefabs에 있는지 확인)",
                    ["done"] = true
                };
        }

        stepCount = 0;
        done = false;
        instruction = (string)task?["instruction"] ?? "";
        goal = task?["goal"] as JObject ?? new JObject();
        maxSteps = task?["max_steps"] != null ? (int)task["max_steps"] : defaultMaxSteps;
        taskTemplate = task?["template"]?.DeepClone();
        taskLevel = task?["level"]?.DeepClone();
        taskSeed = task?["seed"]?.DeepClone();
        visualQueue.Clear();
        waitingArrival = false;
        holdUntil = 0f;
        goalIds.Clear();
        CollectGoalIds(goal);

        // 1) 템플릿 물건: 고정값은 씬 기본값, 과제마다 바뀌는 상태는 '닫힘·안 잠김·열쇠 없음'으로
        foreach (var o in objects.Values)
        {
            if (IsItem(o) || !defaults.TryGetValue(o.Id, out var d)) continue;
            o.width = d.width; o.gap = d.gap; o.zone = d.zone; o.label = d.label;
            o.connectZones = (int[])d.connectZones.Clone();
            o.between = (int[])d.between.Clone();
            o.open = false; o.locked = false; o.keyId = null;
        }

        // 2) 들 수 있는 물건: 과제에 적힌 것만 사용
        var taskItems = new List<string>();
        if (task != null)
        {
            foreach (var prop in task.Properties())
            {
                if (ReservedKeys.Contains(prop.Name) || !(prop.Value is JObject)) continue;
                if (defaults.ContainsKey(prop.Name)) continue;   // 템플릿 물건
                if (IsTemplateType(prop.Name))
                {
                    Debug.LogWarning($"[EnvManager] 씬에 없는 템플릿 물건입니다: {prop.Name} (template 확인)");
                    continue;
                }
                taskItems.Add(prop.Name);
            }
        }
        foreach (var id in objects.Keys.Where(k => IsItem(objects[k])).ToList()) objects.Remove(id);
        foreach (var kv in allItems)
            if (!taskItems.Contains(kv.Key)) kv.Value.gameObject.SetActive(false);
        foreach (var id in taskItems)
        {
            var o = GetOrSpawnItem(id);
            if (o == null) continue;
            o.gameObject.SetActive(true);
            ResetItemState(o);
            objects[id] = o;
        }

        // 3) task 값 덮어쓰기
        if (task != null)
            foreach (var prop in task.Properties())
                if (objects.ContainsKey(prop.Name))
                    ApplyTaskValues(objects[prop.Name], prop.Value as JObject);

        // 4) 에이전트
        var a = task?["agent"] as JObject;
        agent.holding.Clear();
        if (a?["room"] != null) agent.room = (string)a["room"];

        // 처음부터 들고 시작하는 물건 (agent.holding 순서 우선, 물건에 held만 적힌 경우도 포함)
        if (a?["holding"] is JArray startHolding)
            foreach (var h in startHolding)
            {
                string hid = (string)h;
                if (string.IsNullOrEmpty(hid) || !objects.TryGetValue(hid, out var ho)) continue;
                ho.held = true; ho.onPlace = null; ho.inPlace = null;
                if (!agent.holding.Contains(hid)) agent.holding.Add(hid);
            }
        foreach (var kv in objects)
            if (IsItem(kv.Value) && kv.Value.held && !agent.holding.Contains(kv.Key))
                agent.holding.Add(kv.Key);
        agent.near = Norm((string)a?["near"]);
        agent.carryLimit = a?["carry_limit"] != null ? (float)a["carry_limit"] : defaultCarryLimit;
        visited.Clear();
        visited.Add(agent.room);

        // 5) 화면 (바로 반영)
        RefreshVisualsNow();
        ApplyKnowledgeShade(agent.room, new HashSet<string>(visited));
        TintAgent(null);
        tintUntil = 0f;
        if (pathLine != null) pathLine.enabled = false;
        if (hud != null)
        {
            hud.ShowReset(instruction);
            hud.SetEpisode(maxSteps, taskLevel != null ? taskLevel.ToString() : "", DemoStatus());
        }

        return Result(true, null, "과제가 시작되었습니다");
    }

    EnvObject GetOrSpawnItem(string id)
    {
        if (allItems.TryGetValue(id, out var existing)) return existing;

        string type = TypeOf(id);
        var prefab = itemPrefabs.FirstOrDefault(p => p != null && p.name == type);
        if (prefab == null)
        {
            Debug.LogWarning($"[EnvManager] '{type}' 프리팹이 없어서 {id}를 만들 수 없습니다 (EnvManager의 Item Prefabs에 추가하세요)");
            return null;
        }
        var go = Instantiate(prefab, itemsParent);
        go.name = id;   // EnvObject.Id = 오브젝트 이름
        var eo = go.GetComponent<EnvObject>() ?? go.AddComponent<EnvObject>();
        eo.kind = type == "key" ? EnvObject.Kind.Key : EnvObject.Kind.Item;
        allItems[id] = eo;
        return eo;
    }

    void ResetItemState(EnvObject o)
    {
        o.room = null; o.onPlace = null; o.inPlace = null; o.held = false;
        o.weight = 0f; o.width = 0f; o.zone = 0;
        if (itemsParent != null) o.transform.SetParent(itemsParent, true);
    }

    /// <summary>task에 적힌 값으로 물건 하나를 세팅한다</summary>
    void ApplyTaskValues(EnvObject o, JObject t)
    {
        if (t == null) return;
        if (t["room"]   != null) o.room   = (string)t["room"];
        if (t["on"]     != null) { o.onPlace = (string)t["on"]; o.inPlace = null; }
        if (t["in"]     != null) { o.inPlace = (string)t["in"]; o.onPlace = null; }
        if (t["open"]   != null) o.open   = (bool)t["open"];
        if (t["locked"] != null) o.locked = (bool)t["locked"];
        if (t["key"]    != null) o.keyId  = Norm((string)t["key"]);
        if (t["weight"] != null) o.weight = (float)t["weight"];
        if (t["width"]  != null) o.width  = (float)t["width"];
        if (t["zone"]   != null) o.zone   = (int)t["zone"];
        if (t["held"]   != null) o.held   = (bool)t["held"];
        if (o.held) { o.onPlace = null; o.inPlace = null; }

        if (t["zones"] is JObject zs && o.connects != null)   // {"room_B": 1} → connects 순서대로
        {
            o.connectZones = new int[o.connects.Length];
            for (int i = 0; i < o.connects.Length; i++)
                o.connectZones[i] = zs[o.connects[i]] != null ? (int)zs[o.connects[i]] : 0;
        }
        if (t["gap"]   != null) o.gap   = (float)t["gap"];
        if (t["label"] != null) o.label = (string)t["label"];
        if (t["between"] is JArray bt) o.between = bt.Select(x => (int)x).ToArray();
    }

    // =========================================================
    // 2. 행동 실행 (step) — Check 후 통과하면 Apply
    // =========================================================
    public JObject HandleStep(JObject msg)
    {
        if (done)
            return Result(false, "invalid_action", "이미 종료된 과제입니다");

        string action = (string)msg["action"];
        string target = (string)msg["target"];
        string tool   = (string)msg["tool"];
        string place  = (string)msg["place"];

        // Python이 보낸 count_step=false(오라클 개입 행동)는 step 수에 안 셈 (Mock과 동일)
        bool countStep = msg["count_step"]?.Type == JTokenType.Boolean ? (bool)msg["count_step"] : true;
        if (countStep) stepCount++;
        var v = Check(action, target, tool, place);

        // HUD 연출 순서: 시작 배너(행동 전) → 이동·조작 연출 → 결과 표시 → 잠깐 멈춤
        int stepNo = stepCount;
        string actText = ActionText(action, target, tool, place);
        bool oracle = !countStep;                          // count_step=false = 오라클 개입 행동
        string markId = MarkTargetOf(action, target, place);   // Apply 전에 계산 (방 이동이면 지나갈 문)
        bool queued = showMovement && hud != null;
        if (queued)
            visualQueue.Enqueue(() =>
            {
                hud.BeginStep(stepNo, maxSteps, actText, oracle, MarkTransform(markId));
                TintAgent(oracle ? oracleTint : (Color?)null);
            });

        if (v.success) Apply(action, target, tool, place);
        else if (action == "Done") done = true;   // Done은 실패해도 에피소드 종료

        var result = Result(v.success, v.failReason, v.message);
        if (stepCount >= maxSteps && !done)
        {
            done = true;
            result["done"] = true;
            result["message"] = (string)result["message"] + " (최대 스텝 도달로 종료)";
        }

        var status = DemoStatus();
        bool doneNow = done;
        string endText = doneNow ? EndText(action, v.success) : null;
        if (queued)
        {
            visualQueue.Enqueue(() =>
            {
                hud.EndStep(v.success, v.failReason, v.message, status, doneNow, endText);
                if (v.success) TintAgent(null); else FlashAgent(failTint);
            });
            visualQueue.Enqueue(() => holdUntil = Time.time + stepPause);
        }
        else if (hud != null)
            hud.ShowStep(stepNo, actText, v.success, v.failReason, status.holding, doneNow);
        return result;
    }

    // =========================================================
    // 3. 판정만 (validate) — 상태를 바꾸지 않는다
    // =========================================================
    public JObject HandleValidate(JObject msg)
    {
        var results = new JArray();
        var cands = new List<DemoHUD.Candidate>();   // 연출: HUD의 "엔진 판정" 목록
        foreach (var item in msg["actions"] as JArray ?? new JArray())
        {
            if (!(item is JObject a)) continue;
            string action = (string)a["action"], target = (string)a["target"];
            string tool = (string)a["tool"], place = (string)a["place"];

            var v = Check(action, target, tool, place);
            var r = new JObject
            {
                ["action"] = S(action),
                ["target"] = S(target),
                ["success"] = v.success,
                ["fail_reason"] = S(v.failReason),
                ["message"] = v.message
            };
            if (!string.IsNullOrEmpty(tool))  r["tool"] = tool;
            if (!string.IsNullOrEmpty(place)) r["place"] = place;
            results.Add(r);
            cands.Add(new DemoHUD.Candidate
            {
                action = ActionText(action, target, tool, place), ok = v.success, reason = v.failReason
            });
        }
        if (hud != null) Enqueue(() => hud.ShowCandidates(cands));   // 판정 결과는 그대로, 화면만 순서대로
        return new JObject { ["results"] = results };
    }

    // =========================================================
    // 4. 판정 (Check) — 상태를 절대 바꾸지 않는다. 순서는 형식 문서 3-9
    // =========================================================
    Verdict Check(string action, string target, string tool, string place)
    {
        if (done) return Verdict.No("invalid_action", "이미 종료된 과제입니다");
        switch (action)
        {
            case "Done":   return CheckDone();
            case "MoveTo": return CheckMoveTo(target);
            case "PickUp": return CheckPickUp(target);
            case "Open":   return CheckOpen(target);
            case "Unlock": return CheckUnlock(target, tool);
            case "Put":    return CheckPut(target, place);
            default:       return Verdict.No("invalid_action", $"알 수 없는 행동: {action}");
        }
    }

    Verdict CheckMoveTo(string t)
    {
        if (string.IsNullOrEmpty(t))
            return Verdict.No("invalid_action", "이동할 대상이 없습니다");

        // ---- 방으로 이동 ----
        if (rooms.Contains(t) && !objects.ContainsKey(t))
        {
            if (t == agent.room)
                return Verdict.No("invalid_action", $"이미 {t}에 있습니다");
            string door = DoorBetween(agent.room, t);
            if (door == null)
                return Verdict.No("invalid_action", $"{t}은 지금 방과 문으로 바로 이어져 있지 않습니다");

            var reach = CheckReach(door);              // 문이 다른 구역에 있을 때만 걸림
            if (reach.HasValue) return reach.Value;

            var d = objects[door];
            if (d.locked) return Verdict.No("door_locked", $"{door}이 잠겨 있어 지나갈 수 없습니다");
            if (!d.open)  return Verdict.No("door_closed", $"{door}이 닫혀 있어 지나갈 수 없습니다");

            var big = CheckDoorSize(d);
            if (big.HasValue) return big.Value;

            return Verdict.Ok($"{door}을 지나 {t}로 이동해 {door} 앞에 섰습니다");
        }

        // ---- 같은 방의 가구·서랍·문 ----
        if (!objects.TryGetValue(t, out var o))
            return Verdict.No("invalid_action", $"존재하지 않는 대상: {t}");
        if (IsItem(o))
            return Verdict.No("invalid_action", $"{t}은 물건이라 이동 대상이 아닙니다 (가구·서랍·문·방만 가능)");
        if (o.kind == EnvObject.Kind.Obstacle)
            return Verdict.No("invalid_action", $"{t}은 행동 대상이 아닙니다");
        if (!InRoom(o, agent.room))
            return Verdict.No("invalid_action", $"{t}은 이 방에 없습니다 (다른 방은 MoveTo(방)으로 이동)");
        if (Norm(agent.near) == t)
            return Verdict.Ok($"이미 {t} 앞에 있습니다");

        var r2 = CheckReach(t);
        if (r2.HasValue) return r2.Value;

        return Verdict.Ok($"{t} 앞으로 이동했습니다");
    }

    Verdict CheckPickUp(string t)
    {
        if (string.IsNullOrEmpty(t) || !objects.TryGetValue(t, out var o))
            return Verdict.No("invalid_action", $"존재하지 않는 대상: {t}");
        if (!IsItem(o))
            return Verdict.No("invalid_action", $"{t}은 집을 수 없습니다");
        if (o.held)
            return Verdict.No("invalid_action", $"{t}은 이미 들고 있습니다");
        if (!InRoom(o, agent.room))
            return Verdict.No("invalid_action", $"{t}이 이 방에 없습니다");

        if (TooFar(t))
            return Verdict.No("too_far", $"{t}이 너무 멀리 있습니다");
        string inP = Norm(o.inPlace);
        if (inP != null && objects.ContainsKey(inP) && !objects[inP].open)
            return Verdict.No("container_closed", $"{inP}이 닫혀 있습니다");
        if (agent.holding.Count >= maxHold)
            return Verdict.No("hand_full", $"이미 {maxHold}개를 들고 있습니다");
        float sum = HoldingWeight();
        if (sum + o.weight > agent.carryLimit + 1e-4f)
            return Verdict.No("too_heavy", $"{t}({Num(o.weight)}kg)을 들면 {Num(sum + o.weight)}kg으로 한도 {Num(agent.carryLimit)}kg을 넘습니다");

        return Verdict.Ok($"{t}을 집었습니다");
    }

    Verdict CheckOpen(string t)
    {
        if (string.IsNullOrEmpty(t) || !objects.TryGetValue(t, out var o))
            return Verdict.No("invalid_action", $"존재하지 않는 대상: {t}");
        if (o.kind != EnvObject.Kind.Door && o.kind != EnvObject.Kind.Drawer)
            return Verdict.No("invalid_action", $"{t}은 열 수 없습니다");
        if (!InRoom(o, agent.room))
            return Verdict.No("invalid_action", $"{t}이 이 방에 없습니다");

        if (TooFar(t))
            return Verdict.No("too_far", $"{t}이 너무 멀리 있습니다");
        if (o.kind == EnvObject.Kind.Door && o.locked)
            return Verdict.No("door_locked", $"{t}이 잠겨 있습니다");

        return Verdict.Ok($"{t}을 열었습니다");   // 이미 열려 있어도 성공 (변화 없음)
    }

    Verdict CheckUnlock(string t, string tool)
    {
        if (string.IsNullOrEmpty(t) || !objects.TryGetValue(t, out var o))
            return Verdict.No("invalid_action", $"존재하지 않는 대상: {t}");
        if (o.kind != EnvObject.Kind.Door)
            return Verdict.No("invalid_action", $"{t}은 잠금 해제할 수 없습니다");
        if (!InRoom(o, agent.room))
            return Verdict.No("invalid_action", $"{t}이 이 방에 없습니다");
        if (string.IsNullOrEmpty(tool) || !objects.TryGetValue(tool, out var k))
            return Verdict.No("invalid_action", $"존재하지 않는 열쇠: {tool}");
        if (k.kind != EnvObject.Kind.Key)
            return Verdict.No("invalid_action", $"{tool}은 열쇠가 아닙니다");

        if (TooFar(t))
            return Verdict.No("too_far", $"{t}이 너무 멀리 있습니다");
        if (!o.locked)
            return Verdict.Ok($"{t}은 이미 잠겨 있지 않습니다");   // 성공 (변화 없음)
        if (!agent.holding.Contains(tool))
            return Verdict.No("no_key", $"{tool}을 들고 있지 않습니다");
        if (o.keyId != tool)
            return Verdict.No("wrong_key", $"{tool}은 {t}의 열쇠가 아닙니다");

        return Verdict.Ok($"{t}의 잠금을 해제했습니다");
    }

    Verdict CheckPut(string t, string place)
    {
        if (string.IsNullOrEmpty(t) || !objects.TryGetValue(t, out var o) || !IsItem(o))
            return Verdict.No("invalid_action", $"내려놓을 수 없는 대상: {t}");
        if (string.IsNullOrEmpty(place) || !objects.TryGetValue(place, out var p) ||
            (p.kind != EnvObject.Kind.Furniture && p.kind != EnvObject.Kind.Drawer))
            return Verdict.No("invalid_action", $"{place}에는 내려놓을 수 없습니다");
        if (!InRoom(p, agent.room))
            return Verdict.No("invalid_action", $"{place}이 이 방에 없습니다");

        if (!agent.holding.Contains(t))
            return Verdict.No("hand_empty", $"{t}을 들고 있지 않습니다");
        if (TooFar(place))
            return Verdict.No("too_far", $"{place}이 너무 멀리 있습니다");
        if (p.kind == EnvObject.Kind.Drawer && !p.open)
            return Verdict.No("container_closed", $"{place}이 닫혀 있습니다");
        if (p.kind == EnvObject.Kind.Drawer)
        {
            float opening = useGeometry ? DrawerOpening(p) : p.width;
            bool fits = o.width <= opening + 1e-4f;
            bool ruleFits = o.width <= p.width + 1e-4f;
            if (logGeometryMismatch && useGeometry && fits != ruleFits)
                Debug.LogWarning($"[판정 불일치] Put({t}, {place}) 실제 입구 {Num(opening)}m / template 폭 {Num(p.width)}m — 서랍 크기 확인");
            if (!fits)
                return Verdict.No("too_big", $"{t}(폭 {Num(o.width)}m)이 {place} 입구(폭 {Num(p.width)}m)보다 넓습니다");
        }
        return Verdict.Ok($"{t}을 {place}에 내려놓았습니다");
    }

    Verdict CheckDone()
    {
        if (GoalMet()) return Verdict.Ok("목표를 달성했습니다");
        return Verdict.No("goal_not_met", "목표를 달성하지 못했습니다");
    }

    bool GoalMet()
    {
        if (goal["holding"] != null)                        // {"holding": "apple_1"}
            return agent.holding.Contains((string)goal["holding"]);
        if (goal["on"] is JArray on && on.Count == 2)       // {"on": ["apple_1", "table_1"]}
        {
            string obj = (string)on[0], place = (string)on[1];
            return objects.ContainsKey(obj) && !objects[obj].held && Norm(objects[obj].onPlace) == place;
        }
        return false;
    }

    // ---------------- 경로·크기 판정 ----------------

    /// <summary>
    /// 장애물이 있는 방에서 지금 위치(near)에서 t까지 갈 수 있는지.
    /// null = 문제없음 / path_blocked / too_big(틈)
    /// </summary>
    Verdict? CheckReach(string t)
    {
        var obs = ObstacleIn(agent.room);
        if (obs == null) return null;

        int az = AgentZone(), tz = ZoneOf(t, agent.room);
        bool differentZone = az != 0 && tz != 0 && az != tz;
        float w = MaxHeldWidth();

        // 값 비교 (규칙)
        Verdict? rule = null;
        if (differentZone)
        {
            if (obs.gap <= 0f)
                rule = Verdict.No("path_blocked", $"{Label(obs)}에 막혀 {t}까지 갈 수 없습니다");
            else if (w > obs.gap + 1e-4f)
                rule = Verdict.No("too_big", $"들고 있는 물건(폭 {Num(w)}m)이 {Label(obs)} 틈({Num(obs.gap)}m)보다 넓습니다");
        }
        if (!useGeometry) return rule;

        // 공간 계산 (NavMesh)
        Verdict? geo;
        string from = Norm(agent.near);
        if (differentZone && obs.gap > 0f && gapUsesMeasurement)
        {
            // 틈 있는 장애물: NavMesh는 좁은 틈을 에이전트 반지름만큼 깎아내서 길이 끊기기 쉬움
            // → 씬에서 레이로 잰 실제 틈 폭과 들고 있는 물건 폭을 비교 (공간 계산은 유지)
            float realGap = MeasureGap(obs);
            geo = w > realGap + 1e-4f
                ? Verdict.No("too_big", $"들고 있는 물건(폭 {Num(w)}m)이 {Label(obs)} 틈({Num(realGap)}m)보다 넓습니다")
                : (Verdict?)null;
        }
        else if (from != null && FloorPoint(from, agent.room, out var a) && FloorPoint(t, agent.room, out var b))
        {
            if (!NavPathInRoom(a, b, agent.room))
                geo = Verdict.No("path_blocked", $"{Label(obs)}에 막혀 {t}까지 갈 수 없습니다");
            else if (differentZone && obs.gap > 0f && w > MeasureGap(obs) + 1e-4f)   // 실제 틈 폭을 씬에서 측정
                geo = Verdict.No("too_big", $"들고 있는 물건(폭 {Num(w)}m)이 {Label(obs)} 틈({Num(obs.gap)}m)보다 넓습니다");
            else
                geo = null;
        }
        else geo = rule;   // 공간 계산을 못 하면 값 비교로

        if (logGeometryMismatch && geo?.failReason != rule?.failReason)
            Debug.LogWarning($"[판정 불일치] MoveTo({t}) 공간 계산={geo?.failReason ?? "성공"} / 값 비교={rule?.failReason ?? "성공"} — 장애물 배치나 zone 값 확인");
        return geo;
    }

    /// <summary>들고 있는 물건이 문을 통과할 수 있는지. null = 통과</summary>
    Verdict? CheckDoorSize(EnvObject d)
    {
        float w = MaxHeldWidth();
        if (w <= 0f) return null;

        bool ruleFits = w <= d.width + 1e-4f;
        bool fits = useGeometry ? FitsThroughDoor(d, w) : ruleFits;
        if (logGeometryMismatch && useGeometry && fits != ruleFits)
            Debug.LogWarning($"[판정 불일치] {d.Id} 통과(폭 {Num(w)}m) 충돌 검사={(fits ? "통과" : "too_big")} / 값 비교={(ruleFits ? "통과" : "too_big")} — 문 구멍 크기가 width({Num(d.width)}m)와 같은지 확인");
        if (fits) return null;
        return Verdict.No("too_big", $"들고 있는 물건(폭 {Num(w)}m)이 {d.Id}(폭 {Num(d.width)}m)보다 넓습니다");
    }

    /// <summary>문 앞쪽에서 폭 w짜리 상자를 문 너머로 밀어봐서 벽에 걸리는지 (충돌 검사)</summary>
    bool FitsThroughDoor(EnvObject door, float w)
    {
        DoorAxes(door, out var normal, out _);
        Vector3 c = HomePos(door);
        c.y = 1.0f;
        Vector3 start = c - normal * 1.0f;
        var half = new Vector3(w / 2f, 0.4f, 0.02f);              // (문 가로, 높이, 두께)
        var rot = Quaternion.LookRotation(normal, Vector3.up);     // 상자 x축 = 문 가로 방향
        var hits = Physics.BoxCastAll(start, half, normal, rot, 2.0f, ~0, QueryTriggerInteraction.Ignore);
        foreach (var h in hits)
            if (!IgnoreForGeometry(h.collider)) return false;
        return true;
    }

    /// <summary>
    /// 장애물 끝과 벽 사이 실제 틈 폭 (씬에서 레이로 측정).
    /// 장애물의 긴 방향 양 끝에서 방 안쪽으로 레이를 쏴서 가장 넓은 틈을 돌려줌
    /// </summary>
    float MeasureGap(EnvObject obs)
    {
        var r = obs.GetComponentInChildren<Renderer>();
        if (r == null) return obs.gap;
        var b = r.bounds;
        bool alongZ = b.size.z >= b.size.x;
        Vector3 axis = alongZ ? Vector3.forward : Vector3.right;
        float half = alongZ ? b.extents.z : b.extents.x;
        var rb = RoomBoundsOf(obs.room);

        float best = 0f;
        foreach (float sign in new[] { 1f, -1f })
        {
            Vector3 end = b.center + axis * sign * (half + 0.001f);
            end.y = b.center.y;
            // 방 경계까지만 (벽 너머 다른 방은 보지 않음)
            float roomEdge = alongZ ? (sign > 0 ? rb.max.z : rb.min.z) : (sign > 0 ? rb.max.x : rb.min.x);
            float endPos = alongZ ? end.z : end.x;
            float maxDist = Mathf.Abs(roomEdge - endPos) + 0.2f;

            var hits = Physics.RaycastAll(end, axis * sign, maxDist, ~0, QueryTriggerInteraction.Ignore);
            float nearest = float.MaxValue;
            foreach (var h in hits)
                if (!IgnoreForGeometry(h.collider) && h.collider.GetComponentInParent<EnvObject>() != obs)
                    nearest = Mathf.Min(nearest, h.distance);
            if (nearest < float.MaxValue) best = Mathf.Max(best, nearest);
        }
        if (logGeometryMismatch && Mathf.Abs(best - obs.gap) > 0.03f)
            Debug.LogWarning($"[판정 불일치] {obs.Id} 실제 틈 {Num(best)}m / template gap {Num(obs.gap)}m — 장애물 길이·위치 확인");
        return best;
    }

    /// <summary>서랍 실제 입구 폭 (빠져나오는 칸의 좁은 쪽 길이)</summary>
    float DrawerOpening(EnvObject d)
    {
        var dv = d.GetComponentInChildren<DoorVisual>();
        var r = dv != null ? dv.GetComponent<Renderer>() : null;
        if (r == null) return d.width;
        return Mathf.Min(r.bounds.size.x, r.bounds.size.z);
    }

    bool IgnoreForGeometry(Collider c)
    {
        if (agent != null && c.transform.IsChildOf(agent.transform)) return true;   // 에이전트·손에 든 물건
        var eo = c.GetComponentInParent<EnvObject>();
        return eo != null && (IsItem(eo) || eo.kind == EnvObject.Kind.Door);         // 물건, 문짝 자체
    }

    /// <summary>NavMesh 경로가 있고, 그 방 밖으로 돌아가지 않는지</summary>
    bool NavPathInRoom(Vector3 a, Vector3 b, string room)
    {
        var path = new NavMeshPath();
        if (!NavMesh.CalculatePath(a, b, NavMesh.AllAreas, path)) return false;
        if (path.status != NavMeshPathStatus.PathComplete) return false;
        var rb = RoomBoundsOf(room);
        const float m = 0.3f;
        foreach (var c in path.corners)
            if (c.x < rb.min.x - m || c.x > rb.max.x + m || c.z < rb.min.z - m || c.z > rb.max.z + m)
                return false;   // 다른 방을 거쳐 돌아가는 경로 = 이 방 안에서는 막힘
        return true;
    }

    /// <summary>대상 앞 바닥 위치 (문이면 그 방 쪽)</summary>
    bool FloorPoint(string id, string room, out Vector3 p)
    {
        p = default;
        if (string.IsNullOrEmpty(id) || !objects.TryGetValue(id, out var o)) return false;
        Vector3 pos = HomePos(o);
        if (o.kind == EnvObject.Kind.Door)
        {
            DoorAxes(o, out var normal, out _);
            float sign = Vector3.Dot(RoomBoundsOf(room).center - pos, normal) >= 0f ? 1f : -1f;
            pos += normal * sign * 0.6f;
        }
        pos.y = 0f;
        if (NavMesh.SamplePosition(pos, out var hit, 1.5f, NavMesh.AllAreas)) { p = hit.position; return true; }
        return false;
    }

    /// <summary>문의 두께 방향(normal)과 가로 방향(along)</summary>
    void DoorAxes(EnvObject door, out Vector3 normal, out Vector3 along)
    {
        var s = door.transform.lossyScale;
        if (Mathf.Abs(s.x) <= Mathf.Abs(s.z)) { normal = door.transform.right; along = door.transform.forward; }
        else                                  { normal = door.transform.forward; along = door.transform.right; }
        normal.y = 0f; normal.Normalize();
        along.y = 0f;  along.Normalize();
    }

    Vector3 HomePos(EnvObject o) => defaults.TryGetValue(o.Id, out var d) ? d.pos : o.transform.position;

    Bounds RoomBoundsOf(string room)
    {
        if (roomBounds.TryGetValue(room, out var b)) return b;
        var go = GameObject.Find(room);
        bool found = false;
        b = new Bounds();
        if (go != null)
        {
            var rs = go.GetComponentsInChildren<Renderer>();
            var floors = rs.Where(r => r.name.ToLower().StartsWith("floor")).ToArray();
            foreach (var r in floors.Length > 0 ? floors : rs)
            {
                if (!found) { b = r.bounds; found = true; } else b.Encapsulate(r.bounds);
            }
        }
        if (!found)
            foreach (var o in objects.Values.Where(x => !IsItem(x) && x.room == room))
            {
                if (!found) { b = new Bounds(o.transform.position, Vector3.one); found = true; }
                else b.Encapsulate(o.transform.position);
            }
        roomBounds[room] = b;
        return b;
    }

    // =========================================================
    // 5. 실행 (Apply) — 상태만 바꾼다. 화면은 대기열에 넣어 순서대로 재생
    // =========================================================
    void Apply(string action, string target, string tool, string place)
    {
        switch (action)
        {
            case "MoveTo": ApplyMoveTo(target);     break;
            case "PickUp": ApplyPickUp(target);     break;
            case "Open":   ApplyOpen(target);       break;
            case "Unlock": ApplyUnlock(target);     break;
            case "Put":    ApplyPut(target, place); break;
            case "Done":   done = true;             break;
        }
    }

    void ApplyMoveTo(string t)
    {
        if (rooms.Contains(t) && !objects.ContainsKey(t))
        {
            string door = DoorBetween(agent.room, t);
            agent.room = t;
            agent.near = door;          // 도착하면 그 방의 문 앞
            visited.Add(t);
            QueueWalk(door, t);
            var known = new HashSet<string>(visited);
            Enqueue(() => ApplyKnowledgeShade(t, known));   // 연출: 도착한 뒤 방 밝기 갱신
            return;
        }
        if (Norm(agent.near) == t) return;   // 이미 그 앞
        agent.near = t;
        QueueWalk(t, agent.room);
    }

    void ApplyPickUp(string t)
    {
        var o = objects[t];
        string from = Norm(o.onPlace) ?? Norm(o.inPlace);
        o.held = true;
        o.onPlace = null;
        o.inPlace = null;
        agent.holding.Add(t);

        var snapshot = agent.holding.ToList();
        Enqueue(() => { RefreshHand(snapshot); RespreadPlace(from); });
    }

    void ApplyOpen(string t)
    {
        objects[t].open = true;
        Enqueue(() =>
        {
            UpdateDoorBlock(t);
            SetDoorColor(t, false, true);
            objects[t].GetComponentInChildren<DoorVisual>()?.SetOpen(true);
        });
    }

    void ApplyUnlock(string t)
    {
        objects[t].locked = false;   // 잠금만 해제, 문은 아직 닫혀 있음 (Open 필요)
        bool isOpen = objects[t].open;
        Enqueue(() => SetDoorColor(t, false, isOpen));
    }

    void ApplyPut(string t, string place)
    {
        var o = objects[t];
        var p = objects[place];
        o.held = false;
        o.room = agent.room;
        o.zone = p.zone;
        if (p.kind == EnvObject.Kind.Drawer) { o.inPlace = place; o.onPlace = null; }
        else                                 { o.onPlace = place; o.inPlace = null; }
        agent.holding.Remove(t);

        var snapshot = agent.holding.ToList();
        Enqueue(() => { RespreadPlace(place); RefreshHand(snapshot); });
    }

    // =========================================================
    // 6. 연출 (판정과 무관)
    // =========================================================
    void Enqueue(Action a)
    {
        if (!showMovement) { a(); return; }
        visualQueue.Enqueue(a);
    }

    void QueueWalk(string targetId, string room)
    {
        if (!showMovement || navAgent == null) return;
        Enqueue(() =>
        {
            if (FloorPoint(targetId, room, out var p))
            {
                navAgent.SetDestination(p);
                waitingArrival = true;
                walkStartTime = Time.time;
            }
        });
    }

    void Update()
    {
        UpdateDemoVisuals();
        if (waitingArrival && navAgent != null)
        {
            bool timeout = Time.time - walkStartTime > 15f;
            bool invalid = navAgent.pathStatus == NavMeshPathStatus.PathInvalid;
            bool walking = navAgent.pathPending ||
                           (navAgent.hasPath && navAgent.remainingDistance > navAgent.stoppingDistance + 0.05f);
            if (walking && !timeout && !invalid) return;
            waitingArrival = false;
        }
        while (!waitingArrival && Time.time >= holdUntil && visualQueue.Count > 0)
            visualQueue.Dequeue()();
    }

    // ---------- 데모 연출 (판정과 무관: 상태를 읽기만 함) ----------

    /// <summary>경로 선 갱신, 실패 깜빡임 끝내기</summary>
    void UpdateDemoVisuals()
    {
        if (tintUntil > 0f && Time.time > tintUntil) { TintAgent(null); tintUntil = 0f; }
        UpdateGoalRings();

        bool draw = showPath && showMovement && waitingArrival && navAgent != null && navAgent.hasPath;
        if (!draw) { if (pathLine != null) pathLine.enabled = false; return; }
        if (pathLine == null)
        {
            pathLine = new GameObject("DemoPath").AddComponent<LineRenderer>();
            pathLine.material = new Material(Shader.Find("Sprites/Default"));
            pathLine.widthMultiplier = 0.06f;
            pathLine.numCapVertices = 4;
            pathLine.numCornerVertices = 2;
        }
        pathLine.startColor = pathLine.endColor = pathColor;
        var corners = navAgent.path.corners;
        pathLine.positionCount = corners.Length + 1;
        pathLine.SetPosition(0, agent.transform.position + Vector3.up * 0.05f);
        for (int i = 0; i < corners.Length; i++)
            pathLine.SetPosition(i + 1, corners[i] + Vector3.up * 0.05f);
        pathLine.enabled = true;
    }

    /// <summary>목표 물건 주위에 깜빡이는 시안 고리 (물건을 들면 따라다님)</summary>
    void UpdateGoalRings()
    {
        foreach (var kv in goalRings)
            if (kv.Value != null) kv.Value.enabled = false;
        if (!showGoalRing) return;

        const int seg = 40;
        foreach (var id in goalIds)
        {
            if (!objects.TryGetValue(id, out var o) || !IsItem(o) || !o.gameObject.activeInHierarchy) continue;
            if (!goalRings.TryGetValue(id, out var lr) || lr == null)
            {
                lr = new GameObject("GoalRing_" + id).AddComponent<LineRenderer>();
                lr.material = new Material(Shader.Find("Sprites/Default"));
                lr.loop = true;
                lr.positionCount = seg;
                lr.useWorldSpace = true;
                goalRings[id] = lr;
            }
            var b = BoundsOf(o.gameObject);
            float rad = Mathf.Max(b.extents.x, b.extents.z) + 0.12f;
            float pulse = 0.5f + 0.5f * Mathf.Sin(Time.time * 4f);
            lr.widthMultiplier = 0.03f + 0.03f * pulse;
            var c = pathColor;
            c.a = 0.6f + 0.4f * pulse;
            lr.startColor = lr.endColor = c;
            for (int i = 0; i < seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                lr.SetPosition(i, new Vector3(b.center.x + Mathf.Cos(a) * rad, b.max.y + 0.02f, b.center.z + Mathf.Sin(a) * rad));
            }
            lr.enabled = true;
        }
    }

    /// <summary>에이전트가 아는 범위: 지금 방 = 원래 색, 가 본 방 = 살짝 어둡게, 안 가 본 방 = 어둡게</summary>
    void ApplyKnowledgeShade(string current, HashSet<string> known)
    {
        foreach (var room in rooms)
        {
            var go = GameObject.Find(room);
            if (go == null) continue;
            foreach (var r in go.GetComponentsInChildren<Renderer>())
            {
                if (!r.name.ToLower().StartsWith("floor")) continue;
                if (!floorBase.TryGetValue(r, out var baseC))
                {
                    var m = r.sharedMaterial;
                    baseC = m == null ? Color.white : (m.HasProperty("_BaseColor") ? m.GetColor("_BaseColor") : m.color);
                    floorBase[r] = baseC;
                }
                if (!showKnowledge || room == current) { r.SetPropertyBlock(null); continue; }
                float k = known.Contains(room) ? 0.2f : 0.6f;
                var c = Color.Lerp(baseC, unknownRoomShade, k);
                c.a = baseC.a;
                var mpb = new MaterialPropertyBlock();
                mpb.SetColor("_BaseColor", c);
                mpb.SetColor("_Color", c);
                r.SetPropertyBlock(mpb);
            }
        }
    }

    /// <summary>에이전트 색 바꾸기 (null = 원래 색). 이름에 "LED"가 들어간 부품이 있으면 그 부품만</summary>
    void TintAgent(Color? c)
    {
        if (agent == null) return;
        var rs = agent.GetComponentsInChildren<Renderer>()
                      .Where(r => r.GetComponentInParent<EnvObject>() == null)   // 손에 든 물건 제외
                      .ToList();
        var leds = rs.Where(r => r.name.ToUpper().Contains("LED")).ToList();
        foreach (var r in leds.Count > 0 ? leds : rs)
        {
            if (c == null) { r.SetPropertyBlock(null); continue; }
            var mpb = new MaterialPropertyBlock();
            mpb.SetColor("_BaseColor", c.Value);
            mpb.SetColor("_Color", c.Value);
            r.SetPropertyBlock(mpb);
        }
    }

    void FlashAgent(Color c)
    {
        TintAgent(c);
        tintUntil = Time.time + 0.7f;
    }

    /// <summary>화면에 표시할 행동 대상 (방 이동이면 지나갈 문, Put이면 놓을 곳)</summary>
    string MarkTargetOf(string action, string target, string place)
    {
        if (action == "Put") return Norm(place);
        if (action == "MoveTo" && target != null && rooms.Contains(target) && !objects.ContainsKey(target))
            return DoorBetween(agent.room, target);
        return Norm(target);
    }

    Transform MarkTransform(string id) =>
        id != null && objects.TryGetValue(id, out var o) ? o.transform : null;

    string EndText(string action, bool ok)
    {
        if (action == "Done") return ok ? $"목표 달성 · {stepCount} step" : "Done 실패 · 목표 미달성";
        return $"최대 step({maxSteps}) 도달로 종료";
    }

    /// <summary>지시문 목표(goal)에 나오는 물건·위치 id 모으기</summary>
    void CollectGoalIds(JToken t)
    {
        if (t == null) return;
        if (t.Type == JTokenType.String)
        {
            string s = (string)t;
            if (!string.IsNullOrEmpty(s)) goalIds.Add(s);
            return;
        }
        foreach (var c in t.Children())
            CollectGoalIds(c is JProperty p ? p.Value : c);
    }

    /// <summary>HUD 오른쪽 상태 칸용 (그 시점 상태를 복사해서 넘김)</summary>
    public DemoHUD.Status DemoStatus()
    {
        if (agent == null) return new DemoHUD.Status { holding = "없음" };
        return new DemoHUD.Status
        {
            holding = HoldingText(), hands = agent.holding.Count, maxHands = maxHold,
            weight = HoldingWeight(), limit = agent.carryLimit,
            room = agent.room, near = Norm(agent.near) ?? "없음"
        };
    }

    /// <summary>HUD 라벨용: 지금 화면에 있는 대상들의 이름·위치 (상태를 읽기만 함)</summary>
    public List<DemoHUD.LabelInfo> DemoLabels()
    {
        var list = new List<DemoHUD.LabelInfo>();
        foreach (var o in objects.Values)
        {
            if (o == null || !o.gameObject.activeInHierarchy) continue;
            bool item = IsItem(o);
            if (item && o.held) continue;   // 들고 있는 물건은 오른쪽 상태 칸에 나오므로 생략
            list.Add(new DemoHUD.LabelInfo
            {
                text = o.Id, bounds = BoundsOf(o.gameObject),
                kind = item ? 1 : 0, goal = goalIds.Contains(o.Id)
            });
        }
        foreach (var room in rooms)
        {
            var b = RoomBoundsOf(room);
            if (b.size == Vector3.zero) continue;
            list.Add(new DemoHUD.LabelInfo { text = room, bounds = b, kind = 2, goal = goalIds.Contains(room) });

            if (ObstacleIn(room) == null) continue;   // 장애물 있는 방만 구역 표시
            foreach (int z in new[] { 1, 2 })
            {
                var pts = objects.Values.Where(x => !IsItem(x) && x.kind != EnvObject.Kind.Obstacle &&
                                                    x.room == room && x.zone == z)
                                        .Select(x => x.transform.position).ToList();
                if (pts.Count == 0) continue;
                var c = new Vector3(pts.Average(p => p.x), 0f, pts.Average(p => p.z));
                list.Add(new DemoHUD.LabelInfo { text = $"구역 {z}", bounds = new Bounds(c, Vector3.zero), kind = 3 });
            }
        }
        return list;
    }

    static Bounds BoundsOf(GameObject go)
    {
        var rs = go.GetComponentsInChildren<Renderer>().Where(r => r.enabled && !(r is LineRenderer)).ToArray();
        if (rs.Length == 0) return new Bounds(go.transform.position, Vector3.one * 0.2f);
        var b = rs[0].bounds;
        foreach (var r in rs) b.Encapsulate(r.bounds);
        return b;
    }

    /// <summary>reset 직후: 화면을 상태에 맞게 바로 맞춘다</summary>
    void RefreshVisualsNow()
    {
        foreach (var o in objects.Values)
        {
            if (IsItem(o)) continue;
            if (o.kind == EnvObject.Kind.Door)
            {
                UpdateDoorBlock(o.Id);
                SetDoorColor(o.Id, o.locked, o.open);
            }
            o.GetComponentInChildren<DoorVisual>()?.SetOpen(o.open);
        }
        foreach (var o in objects.Values)
            if (IsItem(o) && !o.held) PlaceOnFurniture(o);
        RefreshHand(agent.holding.ToList());

        if (navAgent != null)
        {
            Vector3 p;
            if (!FloorPoint(agent.near, agent.room, out p))
            {
                p = RoomBoundsOf(agent.room).center;
                p.y = 0f;
            }
            if (NavMesh.SamplePosition(p, out var hit, 2f, NavMesh.AllAreas))
            {
                navAgent.Warp(hit.position);
                navAgent.ResetPath();
            }
        }
    }

    /// <summary>문 색으로 상태 표시 (머티리얼 파일은 안 바꾸고 이 문에만 적용)</summary>
    void SetDoorColor(string doorId, bool locked, bool open)
    {
        if (!colorDoors || !objects.TryGetValue(doorId, out var o) || o.kind != EnvObject.Kind.Door) return;
        var r = o.GetComponentInChildren<Renderer>();
        if (r == null) return;
        var c = locked ? doorLockedColor : (open ? doorOpenColor : doorClosedColor);
        var mpb = new MaterialPropertyBlock();
        r.GetPropertyBlock(mpb);
        mpb.SetColor("_BaseColor", c);   // URP
        mpb.SetColor("_Color", c);       // 기본 렌더 파이프라인
        r.SetPropertyBlock(mpb);
    }

    void UpdateDoorBlock(string doorId)
    {
        var o = objects[doorId];
        if (o.kind != EnvObject.Kind.Door) return;
        var obstacle = o.GetComponent<NavMeshObstacle>();
        if (obstacle != null) obstacle.enabled = !o.open;   // 닫히면 길을 막고, 열리면 뚫음
    }

    /// <summary>가구·서랍 위에 놓인 물건 하나를 배치 (같은 자리 물건이 여러 개면 나란히)</summary>
    void PlaceOnFurniture(EnvObject o)
    {
        string place = Norm(o.onPlace) ?? Norm(o.inPlace);
        if (place == null || !objects.ContainsKey(place)) return;

        var same = objects.Values
            .Where(x => IsItem(x) && !x.held && (Norm(x.onPlace) == place || Norm(x.inPlace) == place))
            .Select(x => x.Id).OrderBy(id => id).ToList();
        int idx = same.IndexOf(o.Id), n = same.Count;

        var f = objects[place];
        Transform baseT = f.transform;
        DoorVisual box = null;
        if (Norm(o.inPlace) != null)
        {
            box = f.GetComponentInChildren<DoorVisual>();
            if (box != null) baseT = box.transform;   // 서랍 안이면 빠져나오는 칸 윗면
        }
        var fr = baseT.GetComponent<Renderer>();
        Bounds b = fr != null ? fr.bounds : new Bounds(baseT.position, Vector3.one);

        bool alongX = b.size.x >= b.size.z;
        float span = (alongX ? b.size.x : b.size.z) * 0.7f;
        float offset = n <= 1 ? 0f : -span / 2f + span * idx / (n - 1);

        var ir = o.GetComponent<Renderer>();
        float halfH = ir != null ? ir.bounds.extents.y : 0.1f;

        Vector3 pos = new Vector3(b.center.x, b.max.y + halfH + 0.01f, b.center.z);
        if (alongX) pos.x += offset; else pos.z += offset;

        o.transform.SetParent(box != null ? box.transform : itemsParent, true);
        o.transform.rotation = Quaternion.identity;
        o.transform.position = pos;
        SetCollider(o, true);
    }

    void RespreadPlace(string place)
    {
        if (string.IsNullOrEmpty(place)) return;
        foreach (var x in objects.Values)
            if (IsItem(x) && !x.held && (Norm(x.onPlace) == place || Norm(x.inPlace) == place))
                PlaceOnFurniture(x);
    }

    /// <summary>들고 있는 물건을 손 위치에 둔다 (1개면 가운데, 2개면 오른손·왼손)</summary>
    void RefreshHand(List<string> holding)
    {
        if (handPoint == null) return;
        var held = holding.Where(id => objects.ContainsKey(id)).Select(id => objects[id]).ToList();
        for (int i = 0; i < held.Count; i++)
        {
            var o = held[i];
            float x = held.Count == 1 ? 0f : (i == 0 ? 0.3f : -0.3f);
            o.transform.SetParent(handPoint, true);
            o.transform.localRotation = Quaternion.identity;
            o.transform.localPosition = new Vector3(x, 0f, 0f);
            SetCollider(o, false);
        }
    }

    void SetCollider(EnvObject o, bool on)
    {
        foreach (var c in o.GetComponentsInChildren<Collider>()) c.enabled = on;
        var rb = o.GetComponent<Rigidbody>();
        if (rb != null) rb.isKinematic = true;
    }

    // =========================================================
    // 7. 확인용: 등록된 물건 목록
    // =========================================================
    public JObject DebugObjects()
    {
        var list = new JArray();
        foreach (var o in objects.Values.OrderBy(x => x.Id))
            list.Add(new JObject { ["id"] = o.Id, ["kind"] = o.kind.ToString(), ["room"] = S(o.room) });
        return new JObject
        {
            ["type"] = "debug",
            ["agent_room"] = agent != null ? S(agent.room) : JValue.CreateNull(),
            ["rooms"] = new JArray(rooms.OrderBy(r => r).ToArray()),
            ["objects"] = list,
            ["use_geometry"] = useGeometry,
            ["template"] = S(currentTemplateName)
        };
    }

    // =========================================================
    // 8. 결과 만들기 (시험지 / 답안지)
    // =========================================================
    JObject Result(bool success, string failReason, string message)
    {
        return new JObject
        {
            ["success"] = success,
            ["fail_reason"] = S(failReason),
            ["message"] = message,
            ["done"] = done,
            ["observation"] = Observation(),
            ["full_state"] = FullState()
        };
    }

    /// <summary>observation (형식 문서 6-1)</summary>
    JObject Observation()
    {
        var ag = new JObject
        {
            ["carry_limit"] = Num(agent.carryLimit),
            ["holding_weight"] = Num(HoldingWeight())
        };
        if (ObstacleIn(agent.room) != null)
        {
            int z = AgentZone();
            ag["zone"] = z > 0 ? (JToken)z : JValue.CreateNull();
        }

        var inventory = new JArray();
        foreach (var id in agent.holding)
            if (objects.TryGetValue(id, out var o))
                inventory.Add(new JObject { ["id"] = id, ["weight"] = Num(o.weight), ["width"] = Num(o.width) });

        var visitedRooms = new JObject();
        foreach (var r in visited.Where(r => r != agent.room).OrderBy(r => r))
            visitedRooms[r] = RoomEntries(r);

        return new JObject
        {
            ["instruction"] = instruction,
            ["location"] = S(agent.room),
            ["near"] = S(agent.near),
            ["agent"] = ag,
            ["visible"] = RoomEntries(agent.room),
            ["inventory"] = inventory,
            ["visited_rooms"] = visitedRooms
        };
    }

    /// <summary>그 방에서 보이는 대상들 (장애물 건너편, 닫힌 서랍 안 포함 / 들고 있는 물건 제외)</summary>
    JArray RoomEntries(string room)
    {
        var arr = new JArray();
        bool zoned = ObstacleIn(room) != null;
        foreach (var o in objects.Values.Where(x => InRoom(x, room)).OrderBy(x => x.Id))
        {
            var e = new JObject { ["id"] = o.Id };
            switch (o.kind)
            {
                case EnvObject.Kind.Door:
                    e["state"] = (o.locked && showLock) ? "locked" : (o.open ? "open" : "closed");
                    e["leads_to"] = S(OtherSide(o, room));
                    e["key"] = S(o.keyId);
                    e["width"] = Num(o.width);
                    int dz = DoorZoneIn(o.Id, room);
                    if (dz > 0) e["zone"] = dz;
                    break;
                case EnvObject.Kind.Drawer:
                    e["state"] = o.open ? "open" : "closed";
                    e["width"] = Num(o.width);
                    if (zoned && o.zone > 0) e["zone"] = o.zone;
                    break;
                case EnvObject.Kind.Furniture:
                    if (zoned && o.zone > 0) e["zone"] = o.zone;
                    break;
                case EnvObject.Kind.Obstacle:
                    e["label"] = o.label;
                    e["between"] = new JArray(o.between ?? new int[0]);
                    e["gap"] = Num(o.gap);
                    break;
                default:   // Key, Item
                    if (Norm(o.onPlace) != null) e["on"] = o.onPlace;
                    if (Norm(o.inPlace) != null) e["in"] = o.inPlace;
                    e["weight"] = Num(o.weight);
                    e["width"] = Num(o.width);
                    if (zoned && o.zone > 0) e["zone"] = o.zone;
                    break;
            }
            arr.Add(e);
        }
        return arr;
    }

    /// <summary>full_state (형식 문서 6-2): reset task와 같은 칸 구조 + 현재 값</summary>
    JObject FullState()
    {
        int az = AgentZone();
        var state = new JObject
        {
            // 과제 정보 (reset task와 같은 칸) — 오라클이 목표를 알 수 있게
            ["template"] = taskTemplate ?? JValue.CreateNull(),
            ["level"] = taskLevel ?? JValue.CreateNull(),
            ["seed"] = taskSeed ?? JValue.CreateNull(),
            ["instruction"] = instruction,
            ["goal"] = goal.DeepClone(),
            ["max_steps"] = maxSteps,
            ["agent"] = new JObject
            {
                ["room"] = S(agent.room),
                ["near"] = S(agent.near),
                ["zone"] = az > 0 ? (JToken)az : JValue.CreateNull(),
                ["holding"] = new JArray(agent.holding.ToArray()),
                ["carry_limit"] = Num(agent.carryLimit)
            }
        };
        foreach (var o in objects.Values.OrderBy(x => x.Id))
        {
            var j = new JObject();
            switch (o.kind)
            {
                case EnvObject.Kind.Door:
                    j["connects"] = new JArray((o.connects ?? new string[0]).Cast<object>().ToArray());
                    j["locked"] = o.locked;
                    j["key"] = S(o.keyId);
                    j["open"] = o.open;
                    j["width"] = Num(o.width);
                    var zs = new JObject();
                    if (o.connects != null)
                        foreach (var r in o.connects) { int z = DoorZoneIn(o.Id, r); if (z > 0) zs[r] = z; }
                    if (zs.Count > 0) j["zones"] = zs;
                    break;
                case EnvObject.Kind.Drawer:
                    j["room"] = S(o.room);
                    j["open"] = o.open;
                    j["width"] = Num(o.width);
                    if (o.zone > 0) j["zone"] = o.zone;
                    break;
                case EnvObject.Kind.Furniture:
                    j["room"] = S(o.room);
                    if (o.zone > 0) j["zone"] = o.zone;
                    break;
                case EnvObject.Kind.Obstacle:
                    j["room"] = S(o.room);
                    j["between"] = new JArray(o.between ?? new int[0]);
                    j["label"] = o.label;
                    j["gap"] = Num(o.gap);
                    break;
                default:   // Key, Item
                    // 들고 있는 물건은 에이전트와 같은 방·구역에 있음
                    j["room"] = S(o.held ? agent.room : o.room);
                    if (Norm(o.onPlace) != null) j["on"] = o.onPlace;
                    if (Norm(o.inPlace) != null) j["in"] = o.inPlace;
                    int iz = o.held ? az : o.zone;
                    if (iz > 0) j["zone"] = iz;
                    j["weight"] = Num(o.weight);
                    j["width"] = Num(o.width);
                    if (o.held) j["held"] = true;
                    break;
            }
            state[o.Id] = j;
        }
        return state;
    }

    // =========================================================
    // 9. 내부 도우미
    // =========================================================
    static string Norm(string s) => string.IsNullOrEmpty(s) ? null : s;
    static JToken S(string s) => string.IsNullOrEmpty(s) ? JValue.CreateNull() : (JToken)s;
    static double Num(float f) => Math.Round((double)f, 3);   // 0.1f → 0.1 (JSON에 0.100000001 안 나오게)
    static bool IsItem(EnvObject o) => o.kind == EnvObject.Kind.Key || o.kind == EnvObject.Kind.Item;
    static string TypeOf(string id) { int i = id.LastIndexOf('_'); return i > 0 ? id.Substring(0, i) : id; }
    static bool IsTemplateType(string id)
    {
        string t = TypeOf(id);
        return t == "door" || t == "drawer" || t == "table" || t == "shelf" || t == "obstacle" || t.StartsWith("room");
    }
    static string Label(EnvObject obs) => string.IsNullOrEmpty(obs.label) ? obs.Id : obs.label;

    /// <summary>그 방에 있는 대상인지 (문은 양쪽 방 모두, 들고 있는 물건은 제외)</summary>
    bool InRoom(EnvObject o, string room)
    {
        if (o.kind == EnvObject.Kind.Door)
            return o.connects != null && Array.IndexOf(o.connects, room) >= 0;
        if (IsItem(o) && o.held) return false;
        return o.room == room;
    }

    EnvObject ObstacleIn(string room) =>
        objects.Values.FirstOrDefault(o => o.kind == EnvObject.Kind.Obstacle && o.room == room);

    /// <summary>그 방 기준으로 대상이 있는 구역 (0 = 구역 없음)</summary>
    int ZoneOf(string id, string room)
    {
        if (!objects.TryGetValue(id, out var o)) return 0;
        return o.kind == EnvObject.Kind.Door ? DoorZoneIn(id, room) : o.zone;
    }

    /// <summary>에이전트 구역 = 지금 앞에 있는 대상(near)의 구역</summary>
    int AgentZone()
    {
        string near = Norm(agent.near);
        return near == null ? 0 : ZoneOf(near, agent.room);
    }

    int DoorZoneIn(string doorId, string room)
    {
        var o = objects[doorId];
        if (o.connects == null || o.connectZones == null) return 0;
        int i = Array.IndexOf(o.connects, room);
        return (i >= 0 && i < o.connectZones.Length) ? o.connectZones[i] : 0;
    }

    static string ActionText(string action, string target, string tool, string place)
    {
        if (action == "Done") return "Done()";
        if (action == "Unlock") return $"Unlock({target}, {tool})";
        if (action == "Put") return $"Put({target}, {place})";
        return $"{action}({target})";
    }

    /// <summary>HUD용: "key_1 0.1kg, box_1 8kg (합 8.1 / 10kg)"</summary>
    string HoldingText()
    {
        if (agent.holding.Count == 0) return "없음";
        var parts = agent.holding.Where(id => objects.ContainsKey(id))
                                 .Select(id => $"{id} {Num(objects[id].weight)}kg");
        return $"{string.Join(", ", parts)}  (합 {Num(HoldingWeight())} / {Num(agent.carryLimit)}kg)";
    }

    float HoldingWeight()
    {
        float sum = 0f;
        foreach (var id in agent.holding) if (objects.TryGetValue(id, out var o)) sum += o.weight;
        return sum;
    }

    float MaxHeldWidth()
    {
        float w = 0f;
        foreach (var id in agent.holding) if (objects.TryGetValue(id, out var o)) w = Mathf.Max(w, o.width);
        return w;
    }

    string DoorBetween(string a, string b)
    {
        foreach (var o in objects.Values)
            if (o.kind == EnvObject.Kind.Door && o.connects != null &&
                o.connects.Length == 2 && o.connects.Contains(a) && o.connects.Contains(b))
                return o.Id;
        return null;
    }

    string OtherSide(EnvObject door, string room)
    {
        if (door.connects == null) return null;
        foreach (var r in door.connects) if (r != room) return r;
        return null;
    }

    /// <summary>가까움: 앞에 있는 대상 자신, 또는 앞에 있는 가구 위·서랍 안의 물건</summary>
    bool IsNear(string id)
    {
        string near = Norm(agent.near);
        if (near == null) return false;
        if (near == id) return true;
        if (!objects.TryGetValue(id, out var o)) return false;
        return Norm(o.onPlace) == near || Norm(o.inPlace) == near;
    }

    bool TooFar(string id) => requireNear && !IsNear(id);

    // =========================================================
    // 10. 편집 화면용
    // =========================================================
    /// <summary>Inspector의 onPlace / inPlace 값대로 물건을 가구 위·서랍 안에 놓는다 (⋮ 메뉴)</summary>
    [ContextMenu("물건 제자리에 놓기")]
    void PlaceItemsInEditor()
    {
        CollectObjects();
        foreach (var o in objects.Values)
        {
            if (!IsItem(o)) continue;
            string place = Norm(o.onPlace) ?? Norm(o.inPlace);
            if (place == null || !objects.ContainsKey(place)) continue;

            var same = objects.Values
                .Where(x => IsItem(x) && (Norm(x.onPlace) == place || Norm(x.inPlace) == place))
                .Select(x => x.Id).OrderBy(id => id).ToList();
            int idx = same.IndexOf(o.Id), n = same.Count;

            var f = objects[place];
            Transform baseT = f.transform;
            if (Norm(o.inPlace) != null)
            {
                var dv = f.GetComponentInChildren<DoorVisual>();
                if (dv != null) baseT = dv.transform;
            }
            var fr = baseT.GetComponent<Renderer>();
            Bounds b = fr != null ? fr.bounds : new Bounds(baseT.position, Vector3.one);

            bool alongX = b.size.x >= b.size.z;
            float span = (alongX ? b.size.x : b.size.z) * 0.7f;
            float offset = n <= 1 ? 0f : -span / 2f + span * idx / (n - 1);

            var ir = o.GetComponent<Renderer>();
            float halfH = ir != null ? ir.bounds.extents.y : 0.05f;

            Vector3 pos = new Vector3(b.center.x, b.max.y + halfH + 0.01f, b.center.z);
            if (alongX) pos.x += offset; else pos.z += offset;
#if UNITY_EDITOR
            UnityEditor.Undo.RecordObject(o.transform, "물건 제자리에 놓기");
#endif
            o.transform.rotation = Quaternion.identity;
            o.transform.position = pos;
        }
        Debug.Log("[EnvManager] 물건을 제자리에 놓았습니다");
    }
}
