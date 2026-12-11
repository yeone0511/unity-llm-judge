using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// 물리 과제 장면을 무작위로 뽑고, Unity로 정답을 매겨 팀 형식(JSONL, 한 줄에 샘플 하나)으로 저장하는 생성기.
// - 쌓기(떨어뜨리기): 바닥 상자와 가운데 상자가 놓인 장면에서, 맨 위 상자를 어디에, 얼마나 높이서 떨어뜨릴지가 행동.
//   무너지지 않으면 성공. 높이 0이면 그냥 올려놓기
// - 동적(굴리기): 고정된 경사로, 공, 세워 둔 블록이 있는 장면에서, 공을 어느 높이에서 놓을지가 행동. 블록이 넘어지면 성공
// - 도미노: 경사로, 공, 크기와 무게가 서로 다른 도미노 3~5개가 있는 장면에서, 도미노 사이 간격이 행동.
//   공은 경사로 위쪽 끝에서 출발하고, 마지막 도미노까지 넘어지면 성공
// - 행동 값을 ±1cm 바꿔서 다시 돌려 보고 결과가 같으면 filter_passed = true (쌓기는 위치와 높이 둘 다 흔들어 봄)
// - 같은 scene_id끼리는 장면이 같고 행동만 다르므로, 성공과 실패를 짝지으면 DPO 쌍이 됨
// 좌표: 바닥 윗면이 y=0, y가 위쪽. size와 position 모두 [x, y, z] 순서 (x 가로, y 높이, z 깊이)
public class PhysicsSampleGenerator : MonoBehaviour
{
    [Header("생성 개수")]
    public int seed = 1;                    // 같은 seed면 같은 장면이 나옴
    public int staticScenes = 2;            // 정적 장면 수
    public int dynamicScenes = 3;           // 동적 장면 수
    public int dominoScenes = 10;           // 도미노 장면 수
    public int actionsPerScene = 8;         // 장면마다 시험해 볼 행동 후보 수
    public bool onePairPerScene = true;     // 켜면: 장면마다 필터를 통과한 성공 1개와 실패 1개만 저장 (샘플용)
                                            // 끄면: 시험한 행동을 전부 저장, 필터 통과 못 한 것도 filter_passed=false로 (파일럿용)
    public bool requireBothOutcomes = true; // 켜면: 필터를 통과한 행동 중 성공과 실패가 둘 다 있는 장면만 저장 (DPO 쌍을 만들 수 있는 장면)
    public int maxDrawsPerScene = 20;       // 조건에 맞지 않는 장면은 버리고 다시 뽑는데, 그 최대 횟수

    [Header("흔들림 필터와 시뮬레이션")]
    public float perturb = 0.01f;           // 행동 값을 이만큼 앞뒤로 바꿔서 결과가 같은지 확인 (m)
    public float fixedStep = 0.01f;
    public float simSeconds = 5f;
    public float friction = 0.6f;           // Unity 기본 재질 값을 기록만 함 (바꾸려면 물리 재질을 따로 넣어야 함)

    [Header("정적: 범위 (X = 최소, Y = 최대), 단위 m, kg")]
    public Vector2 bottomWidth = new Vector2(0.30f, 0.50f);
    public Vector2 bottomHeight = new Vector2(0.15f, 0.25f);
    public Vector2 bottomMass = new Vector2(1.0f, 3.0f);
    public Vector2 upperWidth = new Vector2(0.20f, 0.40f);   // 가운데 상자와 맨 위 상자 공통
    public Vector2 upperHeight = new Vector2(0.10f, 0.20f);
    public Vector2 upperMass = new Vector2(0.5f, 2.0f);
    public float boxDepth = 0.30f;
    public float topReach = 0.08f;          // 맨 위 상자 위치 후보: 가운데 상자 양 끝에서 이만큼 바깥까지
    public Vector2 dropHeight = new Vector2(0f, 0f);   // 떨어뜨려 쌓기용 낙하 높이 (m). 0이면 그냥 올려놓기 (시험 결과 공식과 거의 같아서 기본은 0)
    public float collapseDisp = 0.05f;      // 상자 하나라도 5cm 넘게 움직이면 무너짐

    [Header("쌓기 탑: 상자 4개 이상 (3개짜리는 위의 staticScenes로 만듦)")]
    public int[] towerBoxCounts = { 5, 7 };   // 상자 수 단계 (맨 위에 놓을 상자 포함)
    public int towerScenesPerCount = 0;       // 단계마다 장면 수 (0이면 안 만듦)
    public Vector2 towerShift = new Vector2(0.00f, 0.06f);  // 아래 상자들을 한쪽 방향으로 밀어 쌓는 정도 (바로 아래 상자 중심 기준, m). 무게중심이 쌓이며 아래 접촉면에서 무너지는 경우가 생기게 함
    public float towerMassRatio = 2f;         // 가장 무거운 상자 / 가장 가벼운 상자 상한. 높은 탑에서 물리 엔진 오차를 줄이려고
    public Vector2 towerMassBase = new Vector2(0.5f, 1.5f);   // 장면마다 가장 가벼운 상자 질량 범위 (kg). 나머지는 이 값의 towerMassRatio배까지
    public float towerMargin = 0.02f;         // 놓기 전 탑: 각 접촉면에서 위 상자들의 무게중심이 받침 끝보다 이만큼은 안쪽 (m)
    public int towerSolverIterations = 20;    // 탑 상자만 물리 계산 반복 횟수를 늘림 (기본 6). 높이 쌓으면 상자가 서로 파고들며 조금씩 가라앉는 오차를 줄임. 재생 도구도 같은 값
    public int towerSolverVelocityIterations = 5;   // 기본 1
    public float towerSettleDisp = 0.005f;    // 놓기 전 탑을 혼자 두었을 때 이보다 많이 움직이면 버림 (m)
    public int towerMaxDraws = 300;           // 장면 하나를 만들 때 다시 뽑는 최대 횟수

    [Header("도미노: 범위 (X = 최소, Y = 최대), 단위 m, kg. 경사로, 공 질량, 공 반지름은 동적 설정을 같이 씀")]
    public Vector2Int dominoCount = new Vector2Int(3, 5);
    public Vector2 dominoThickness = new Vector2(0.02f, 0.06f);  // 공이 오는 방향 두께
    public Vector2 dominoHeight = new Vector2(0.10f, 0.30f);
    public Vector2 dominoMass = new Vector2(0.05f, 1.00f);
    public float dominoDepth = 0.10f;
    public Vector2 firstDominoDistance = new Vector2(0.20f, 0.40f); // 경사로 낮은 쪽 끝(x=0)에서 첫 도미노 앞면까지
    public float gapMin = 0.02f;            // 간격 후보 최소 (m)
    public float gapMaxFactor = 1.0f;       // 간격 후보 최대 = 앞 도미노들(마지막 제외) 중 가장 높은 높이 × 이 값. 이보다 멀면 어떤 도미노도 다음 도미노에 닿지 못함
    public float dominoSimSeconds = 6f;
    public bool gapCapByMinHeight = false;  // 켜면 간격 상한 = 마지막을 뺀 도미노 중 가장 낮은 높이 - gapCapMargin
                                            // (모든 도미노가 넘어지면 다음 도미노에 닿을 수 있는 간격만 뽑음. 기하로만 풀리는 실패를 없애려는 옵션)
    public float gapCapMargin = 0.01f;      // 상한을 높이와 딱 같게 두면 겨우 닿는 간격이 나와서 이만큼 빼 둠 (m)

    [Header("저장")]
    public string outputFile = "physics_samples.jsonl";   // 프로젝트 폴더 기준. 같은 이름의 요약은 .summary.txt로 저장

    [Header("동적: 범위 (X = 최소, Y = 최대), 단위 m, kg")]
    public float rampLength = 0.6f;
    public float rampThickness = 0.02f;
    public float rampWidth = 0.3f;
    public Vector2 rampHeight = new Vector2(0.20f, 0.35f);   // 장면마다 경사로 높이 (장면 안에서는 고정)
    public float ballRadius = 0.05f;
    public Vector2 ballMass = new Vector2(0.1f, 1.0f);
    public Vector2 blockThickness = new Vector2(0.04f, 0.12f);  // 공이 오는 방향 두께
    public Vector2 blockHeight = new Vector2(0.10f, 0.35f);
    public Vector2 blockMass = new Vector2(0.1f, 1.5f);
    public float blockDepth = 0.10f;
    public Vector2 blockDistance = new Vector2(0.20f, 0.60f);   // 경사로 낮은 쪽 끝(x=0)에서 블록 앞면까지
    public float toppleDeg = 45f;           // 끝났을 때 블록이 45도 넘게 기울어 있으면 넘어짐

    class StaticScene { public float bw, bh, bm, mw, mh, mm, tw, th, tm, midX; }
    class DynamicScene { public float rampH, ballM, t, h, m, dist; }
    class DominoScene { public float rampH, ballM, dist; public float[] t, h, m; }
    class TowerScene { public int n; public float[] w, h, m, x; }   // 0 = bottom, n-1 = top (top의 x는 행동이 정함)
    struct SimResult { public bool success, contact; public float maxTilt, disp; public int fallen; }
    struct Candidate { public float action, action2; public SimResult r; public bool passed; }   // 쌓기: action = x, action2 = 낙하 높이

    System.Random rng;
    int simCounter = 0, staticNo = 0, dynamicNo = 0, dominoNo = 0;

    void Start()
    {
        rng = new System.Random(seed);
        var sb = new StringBuilder();
        int sDraws, dDraws, mDraws;
        int lines = GenerateStatic(sb, out sDraws);
        lines += GenerateDynamic(sb, out dDraws);
        lines += GenerateDomino(sb, out mDraws);
        int tDraws;
        lines += GenerateTower(sb, out tDraws);   // 맨 뒤에 둬서 기존 seed의 쌓기, 굴리기, 도미노 장면은 그대로 나옴
        string path = Path.Combine(Application.dataPath, "..", outputFile);
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        string summary = $"저장: {path} | 샘플 {lines}줄 | 정적 장면 {staticNo}개 (뽑은 횟수 {sDraws}), 동적 장면 {dynamicNo}개 (뽑은 횟수 {dDraws}), 도미노 장면 {dominoNo}개 (뽑은 횟수 {mDraws})"
                       + (towerScenesPerCount > 0 ? $", 탑 장면 {towerSummary} (뽑은 횟수 {tDraws})" : "")
                       + $" | seed {seed}, actionsPerScene {actionsPerScene}, gapCapByMinHeight {gapCapByMinHeight}"
                       + (towerScenesPerCount > 0 ? $", towerShift {towerShift}, towerMargin {towerMargin}, towerMassRatio {towerMassRatio}, towerSolverIterations {towerSolverIterations}/{towerSolverVelocityIterations}" : "");
        File.WriteAllText(Path.ChangeExtension(path, ".summary.txt"), summary, new UTF8Encoding(false));
        Debug.Log(summary);
    }

    // ---------------- 정적: 상자 3개 쌓기 ----------------
    int GenerateStatic(StringBuilder sb, out int draws)
    {
        int lines = 0;
        draws = 0;
        while (staticNo < staticScenes && draws < staticScenes * maxDrawsPerScene)
        {
            draws++;
            var sc = new StaticScene
            {
                bw = U(bottomWidth, 0.01f), bh = U(bottomHeight, 0.01f), bm = U(bottomMass, 0.1f),
                mw = U(upperWidth, 0.01f), mh = U(upperHeight, 0.01f), mm = U(upperMass, 0.1f),
                tw = U(upperWidth, 0.01f), th = U(upperHeight, 0.01f), tm = U(upperMass, 0.1f),
            };
            float half = sc.bw / 2f - 0.03f;   // 가운데 상자가 혼자서도 서 있도록 바닥 상자 안쪽에 놓음
            sc.midX = U(new Vector2(-half, half), 0.01f);

            var range = new Vector2(sc.midX - sc.mw / 2f - topReach, sc.midX + sc.mw / 2f + topReach);
            var cands = new List<Candidate>();
            var used = new HashSet<int>();
            for (int k = 0; k < actionsPerScene * 3 && cands.Count < actionsPerScene; k++)
            {
                float x = U(range, 0.01f);
                float h = Mathf.Max(0f, U(dropHeight, 0.01f));
                if (!used.Add(Mathf.RoundToInt(x * 100f) * 1000 + Mathf.RoundToInt(h * 100f))) continue;
                var c = new Candidate { action = x, action2 = h, r = SimStatic(sc, x, h) };
                // 위치 ±1cm, 높이 ±1cm 모두 같은 결과여야 통과 (높이가 0 아래로 내려가는 쪽은 건너뜀)
                bool useDrop = dropHeight.y > 0f;
                c.passed = SimStatic(sc, x - perturb, h).success == c.r.success
                        && SimStatic(sc, x + perturb, h).success == c.r.success
                        && (!useDrop || SimStatic(sc, x, h + perturb).success == c.r.success)
                        && (!useDrop || h - perturb < 0f || SimStatic(sc, x, h - perturb).success == c.r.success);
                cands.Add(c);
            }

            var keep = Select(cands);
            if (keep == null) continue;
            string sid = $"st_{++staticNo:D4}";
            for (int i = 0; i < keep.Count; i++) { sb.AppendLine(StaticLine(sid, i + 1, sc, keep[i])); lines++; }
            Debug.Log($"[{sid}] 후보 {cands.Count}개 중 필터 통과 {cands.FindAll(c => c.passed).Count}개, 저장 {keep.Count}개");
        }
        return lines;
    }

    SimResult SimStatic(StaticScene sc, float topX, float dropH)
    {
        var scene = NewScene();
        var phys = scene.GetPhysicsScene();
        Ground(scene);
        var bodies = new[]
        {
            Box(scene, new Vector3(sc.bw, sc.bh, boxDepth), sc.bm, new Vector3(0f, sc.bh / 2f, 0f), false),
            Box(scene, new Vector3(sc.mw, sc.mh, boxDepth), sc.mm, new Vector3(sc.midX, sc.bh + sc.mh / 2f, 0f), false),
            Box(scene, new Vector3(sc.tw, sc.th, boxDepth), sc.tm, new Vector3(topX, sc.bh + sc.mh + sc.th / 2f + dropH, 0f), true),
        };
        // 기준 위치: 맨 위 상자는 떨어진 뒤 놓여야 할 위치 (떨어지는 동안 움직인 거리는 무너짐으로 세지 않음)
        var starts = new Vector3[bodies.Length];
        for (int i = 0; i < bodies.Length; i++) starts[i] = bodies[i].position;
        starts[2] = new Vector3(topX, sc.bh + sc.mh + sc.th / 2f, 0f);

        float maxDisp = 0f, maxTilt = 0f;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        // 착지 예상 시간 + 0.05초 뒤부터 측정
        int landStep = Mathf.CeilToInt((Mathf.Sqrt(2f * dropH / Mathf.Abs(Physics.gravity.y)) + 0.05f) / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (k < landStep) continue;
            for (int i = 0; i < bodies.Length; i++)
            {
                maxDisp = Mathf.Max(maxDisp, Vector3.Distance(bodies[i].position, starts[i]));
                maxTilt = Mathf.Max(maxTilt, Vector3.Angle(bodies[i].transform.up, Vector3.up));
            }
        }
        DisposeScene(scene);
        return new SimResult { success = maxDisp <= collapseDisp, contact = true, maxTilt = maxTilt, disp = maxDisp };
    }

    string StaticLine(string sid, int idx, StaticScene sc, Candidate cd)
    {
        float topY = sc.bh + sc.mh + sc.th / 2f;
        string objects = string.Join(", ", new[]
        {
            Obj("bottom", "box", new Vector3(sc.bw, sc.bh, boxDepth), sc.bm, new Vector3(0f, sc.bh / 2f, 0f), Vector3.zero),
            Obj("middle", "box", new Vector3(sc.mw, sc.mh, boxDepth), sc.mm, new Vector3(sc.midX, sc.bh + sc.mh / 2f, 0f), Vector3.zero),
            Obj("top", "box", new Vector3(sc.tw, sc.th, boxDepth), sc.tm, null, Vector3.zero),   // 위치는 행동이 정함
        });
        string action = "{\"action_type\": \"place_top\", \"drop_pos\": " + Arr(new Vector3(cd.action, topY + cd.action2, 0f))
                      + (dropHeight.y > 0f ? ", \"drop_height\": " + F(cd.action2) : "") + "}";
        return Line(sid, idx, objects, action, cd);
    }

    // ---------------- 동적: 굴린 공으로 블록 치기 ----------------
    int GenerateDynamic(StringBuilder sb, out int draws)
    {
        int lines = 0;
        draws = 0;
        while (dynamicNo < dynamicScenes && draws < dynamicScenes * maxDrawsPerScene)
        {
            draws++;
            var sc = new DynamicScene
            {
                rampH = U(rampHeight, 0.01f), ballM = U(ballMass, 0.1f),
                t = U(blockThickness, 0.01f), h = U(blockHeight, 0.01f), m = U(blockMass, 0.1f),
                dist = U(blockDistance, 0.01f),
            };
            float theta = Mathf.Asin(Mathf.Clamp(sc.rampH / rampLength, 0f, 1f));
            float rc = ballRadius * Mathf.Cos(theta), s = Mathf.Sin(theta);
            // 공 중심 높이 범위: 경사면 아래쪽 0.05m 지점부터 위쪽 끝 바로 아래까지, 흔들림 폭만큼 안쪽으로
            var range = new Vector2(rc + 0.05f * s + perturb, rc + (rampLength - ballRadius - 0.01f) * s - perturb);

            var cands = new List<Candidate>();
            var used = new HashSet<int>();
            for (int k = 0; k < actionsPerScene * 3 && cands.Count < actionsPerScene; k++)
            {
                float hgt = U(range, 0.01f);
                if (hgt < range.x) hgt += 0.01f;
                if (hgt > range.y) hgt -= 0.01f;
                if (!used.Add(Mathf.RoundToInt(hgt * 100f))) continue;
                var c = new Candidate { action = hgt, r = SimDynamic(sc, hgt) };
                var lo = SimDynamic(sc, hgt - perturb);
                var hi = SimDynamic(sc, hgt + perturb);
                c.passed = c.r.contact && lo.contact && hi.contact
                           && lo.success == c.r.success && hi.success == c.r.success;
                cands.Add(c);
            }

            var keep = Select(cands);
            if (keep == null) continue;
            string sid = $"dy_{++dynamicNo:D4}";
            for (int i = 0; i < keep.Count; i++) { sb.AppendLine(DynamicLine(sid, i + 1, sc, keep[i])); lines++; }
            Debug.Log($"[{sid}] 후보 {cands.Count}개 중 필터 통과 {cands.FindAll(c => c.passed).Count}개, 저장 {keep.Count}개");
        }
        return lines;
    }

    SimResult SimDynamic(DynamicScene sc, float releaseH)
    {
        var scene = NewScene();
        var phys = scene.GetPhysicsScene();
        Ground(scene);

        float theta = Mathf.Asin(Mathf.Clamp(sc.rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f), down = new Vector3(c, -s, 0f);
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, scene);

        // 공 중심 높이가 releaseH가 되도록 경사면 위에 놓음
        float along = (releaseH - ballRadius * c) / s;
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * ballRadius * 2f;
        ball.transform.position = -down * along + up * ballRadius;
        SceneManager.MoveGameObjectToScene(ball, scene);
        var brb = ball.AddComponent<Rigidbody>();
        brb.mass = sc.ballM;
        brb.maxAngularVelocity = 1000f;   // 기본 회전속도 제한 때문에 공이 느려지는 문제 방지
        brb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        var krb = Box(scene, new Vector3(sc.t, sc.h, blockDepth), sc.m, new Vector3(sc.dist + sc.t / 2f, sc.h / 2f, 0f), true);
        Vector3 start = krb.position;

        bool contact = false;
        float maxTilt = 0f, maxDisp = 0f;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (brb.position.x + ballRadius >= sc.dist - 0.005f) contact = true;
            maxTilt = Mathf.Max(maxTilt, Vector3.Angle(krb.transform.up, Vector3.up));
            maxDisp = Mathf.Max(maxDisp, Vector3.Distance(krb.position, start));
        }
        float finalTilt = Vector3.Angle(krb.transform.up, Vector3.up);
        DisposeScene(scene);
        return new SimResult { success = contact && finalTilt > toppleDeg, contact = contact, maxTilt = maxTilt, disp = maxDisp };
    }

    string DynamicLine(string sid, int idx, DynamicScene sc, Candidate cd)
    {
        float theta = Mathf.Asin(Mathf.Clamp(sc.rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f), down = new Vector3(c, -s, 0f);
        Vector3 rampPos = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        string objects = string.Join(", ", new[]
        {
            Obj("ramp", "box", new Vector3(rampLength, rampThickness, rampWidth), null, rampPos,
                new Vector3(0f, 0f, -theta * Mathf.Rad2Deg)),                                      // 고정된 물체라 mass = null
            Obj("ball", "sphere", Vector3.one * ballRadius * 2f, sc.ballM, null, Vector3.zero),  // 위치는 행동이 정함
            Obj("block", "box", new Vector3(sc.t, sc.h, blockDepth), sc.m, new Vector3(sc.dist + sc.t / 2f, sc.h / 2f, 0f), Vector3.zero),
        });
        string action = "{\"action_type\": \"release_ball\", \"release_height\": " + F(cd.action) + "}";
        return Line(sid, idx, objects, action, cd);
    }

    // ---------------- 도미노 ----------------
    int GenerateDomino(StringBuilder sb, out int draws)
    {
        int lines = 0;
        draws = 0;
        while (dominoNo < dominoScenes && draws < dominoScenes * maxDrawsPerScene)
        {
            draws++;
            int n = rng.Next(dominoCount.x, dominoCount.y + 1);
            var sc = new DominoScene
            {
                rampH = U(rampHeight, 0.01f), ballM = U(ballMass, 0.1f), dist = U(firstDominoDistance, 0.01f),
                t = new float[n], h = new float[n], m = new float[n],
            };
            for (int i = 0; i < n; i++)
            {
                sc.t[i] = U(dominoThickness, 0.01f);
                sc.h[i] = U(dominoHeight, 0.01f);
                sc.m[i] = Mathf.Max(0.01f, U(dominoMass, 0.01f));
            }
            // 넘어지면서 다음 도미노에 닿을 수 있는 최대 간격 = 앞 도미노들(마지막 제외) 중 가장 높은 높이
            float maxReach = 0f, minReach = float.MaxValue;
            for (int i = 0; i < n - 1; i++) { maxReach = Mathf.Max(maxReach, sc.h[i]); minReach = Mathf.Min(minReach, sc.h[i]); }

            // 간격 후보: 흔들어도 gapMin 아래로 내려가지 않게, 닿을 수 있는 거리 안에서
            // gapCapByMinHeight를 켜면 가장 낮은 도미노도 다음 도미노에 닿는 간격까지만 (기하로 풀리는 실패 제외)
            float upper = gapCapByMinHeight ? minReach - gapCapMargin : maxReach * gapMaxFactor;
            var range = new Vector2(gapMin + perturb, upper);
            if (range.y <= range.x) continue;   // 간격 후보가 없으면 장면을 다시 뽑음
            var cands = new List<Candidate>();
            var used = new HashSet<int>();
            for (int k = 0; k < actionsPerScene * 3 && cands.Count < actionsPerScene; k++)
            {
                float g = Mathf.Max(range.x, U(range, 0.01f));
                if (!used.Add(Mathf.RoundToInt(g * 100f))) continue;
                var c = new Candidate { action = g, r = SimDomino(sc, g) };
                var lo = SimDomino(sc, g - perturb);
                var hi = SimDomino(sc, g + perturb);
                c.passed = c.r.contact && lo.contact && hi.contact
                           && lo.success == c.r.success && hi.success == c.r.success;
                cands.Add(c);
            }

            var keep = Select(cands);
            if (keep == null) continue;
            string sid = $"dm_{++dominoNo:D4}";
            for (int i = 0; i < keep.Count; i++) { sb.AppendLine(DominoLine(sid, i + 1, sc, keep[i])); lines++; }
            Debug.Log($"[{sid}] 도미노 {n}개, 후보 {cands.Count}개 중 필터 통과 {cands.FindAll(c => c.passed).Count}개, 저장 {keep.Count}개");
        }
        return lines;
    }

    SimResult SimDomino(DominoScene sc, float gap)
    {
        var scene = NewScene();
        var phys = scene.GetPhysicsScene();
        Ground(scene);

        float theta = Mathf.Asin(Mathf.Clamp(sc.rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f), down = new Vector3(c, -s, 0f);
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, scene);

        // 공은 경사로 위쪽 끝 바로 아래에서 출발 (장면마다 고정)
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * ballRadius * 2f;
        ball.transform.position = DominoBallStart(theta);
        SceneManager.MoveGameObjectToScene(ball, scene);
        var brb = ball.AddComponent<Rigidbody>();
        brb.mass = sc.ballM;
        brb.maxAngularVelocity = 1000f;
        brb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        // 도미노: 첫 도미노 앞면은 sc.dist, 그 뒤로 간격 gap씩 띄워 세움
        int n = sc.t.Length;
        var doms = new Rigidbody[n];
        float x = sc.dist;
        for (int i = 0; i < n; i++)
        {
            doms[i] = Box(scene, new Vector3(sc.t[i], sc.h[i], dominoDepth), sc.m[i], new Vector3(x + sc.t[i] / 2f, sc.h[i] / 2f, 0f), true);
            x += sc.t[i] + gap;
        }
        var last = doms[n - 1];
        Vector3 lastStart = last.position;

        bool contact = false;
        float maxTilt = 0f, maxDisp = 0f;
        int steps = Mathf.RoundToInt(dominoSimSeconds / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (brb.position.x + ballRadius >= sc.dist - 0.005f) contact = true;
            maxTilt = Mathf.Max(maxTilt, Vector3.Angle(last.transform.up, Vector3.up));
            maxDisp = Mathf.Max(maxDisp, Vector3.Distance(last.position, lastStart));
        }
        int fallen = 0;
        for (int i = 0; i < n; i++)
            if (Vector3.Angle(doms[i].transform.up, Vector3.up) > toppleDeg) fallen++;
        float finalTilt = Vector3.Angle(last.transform.up, Vector3.up);
        DisposeScene(scene);
        return new SimResult { success = contact && finalTilt > toppleDeg, contact = contact, maxTilt = maxTilt, disp = maxDisp, fallen = fallen };
    }

    Vector3 DominoBallStart(float theta)
    {
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f), down = new Vector3(c, -s, 0f);
        float along = rampLength - ballRadius - 0.01f;
        return -down * along + up * ballRadius;
    }

    string DominoLine(string sid, int idx, DominoScene sc, Candidate cd)
    {
        float theta = Mathf.Asin(Mathf.Clamp(sc.rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f), down = new Vector3(c, -s, 0f);
        Vector3 rampPos = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        var objs = new List<string>
        {
            Obj("ramp", "box", new Vector3(rampLength, rampThickness, rampWidth), null, rampPos,
                new Vector3(0f, 0f, -theta * Mathf.Rad2Deg)),
            Obj("ball", "sphere", Vector3.one * ballRadius * 2f, sc.ballM, DominoBallStart(theta), Vector3.zero),  // 정지 상태에서 출발
        };
        for (int i = 0; i < sc.t.Length; i++)
        {
            // 첫 도미노만 위치가 정해져 있고, 나머지는 간격(행동)에 따라 정해짐
            Vector3? pos = i == 0 ? (Vector3?)new Vector3(sc.dist + sc.t[0] / 2f, sc.h[0] / 2f, 0f) : null;
            objs.Add(Obj("domino_" + (i + 1), "box", new Vector3(sc.t[i], sc.h[i], dominoDepth), sc.m[i], pos, Vector3.zero));
        }
        string action = "{\"action_type\": \"set_gap\", \"domino_gap\": " + F(cd.action) + "}";
        return Line(sid, idx, string.Join(", ", objs), action, cd, ", \"fallen_count\": " + cd.r.fallen);
    }

    // ---------------- 쌓기 탑: 상자 4개 이상 ----------------
    string towerSummary = "";

    int GenerateTower(StringBuilder sb, out int draws)
    {
        int lines = 0;
        draws = 0;
        if (towerScenesPerCount <= 0 || towerBoxCounts == null) return 0;
        var parts = new List<string>();
        foreach (int n in towerBoxCounts)
        {
            if (n < 3) continue;
            int made = 0, tries = 0, rejDraw = 0, rejBase = 0, rejSelect = 0, allSucc = 0, allFail = 0;
            var drifts = new List<float>();
            while (made < towerScenesPerCount && tries < towerScenesPerCount * towerMaxDraws)
            {
                tries++;
                draws++;
                var sc = DrawTower(n);
                if (sc == null) { rejDraw++; continue; }          // 받침이나 무게중심 조건에 안 맞음
                float drift;
                bool stable = TowerBaseStable(sc, out drift);
                drifts.Add(drift);
                if (!stable) { rejBase++; continue; }             // 놓기 전 탑이 혼자 서 있지 않음

                // 행동 후보: 바로 아래 상자 양 끝에서 topReach 바깥까지 (3개짜리와 같은 규칙)
                int below = n - 2;
                var range = new Vector2(sc.x[below] - sc.w[below] / 2f - topReach, sc.x[below] + sc.w[below] / 2f + topReach);
                var cands = new List<Candidate>();
                var used = new HashSet<int>();
                for (int k = 0; k < actionsPerScene * 3 && cands.Count < actionsPerScene; k++)
                {
                    float x = U(range, 0.01f);
                    if (!used.Add(Mathf.RoundToInt(x * 100f))) continue;
                    var c = new Candidate { action = x, r = SimTower(sc, x) };
                    c.passed = SimTower(sc, x - perturb).success == c.r.success
                            && SimTower(sc, x + perturb).success == c.r.success;
                    cands.Add(c);
                }

                var keep = Select(cands);
                if (keep == null)
                {
                    rejSelect++;
                    if (!cands.Exists(c => c.passed && !c.r.success)) allSucc++;
                    if (!cands.Exists(c => c.passed && c.r.success)) allFail++;
                    continue;
                }
                string sid = $"st_n{n}_{++made:D4}";
                for (int i = 0; i < keep.Count; i++) { sb.AppendLine(TowerLine(sid, i + 1, sc, keep[i])); lines++; }
                Debug.Log($"[{sid}] 후보 {cands.Count}개 중 필터 통과 {cands.FindAll(c => c.passed).Count}개, 저장 {keep.Count}개");
            }
            drifts.Sort();
            string driftText = drifts.Count == 0 ? "-" : $"중앙값 {drifts[drifts.Count / 2] * 1000f:0.0}mm, 최대 {drifts[drifts.Count - 1] * 1000f:0.0}mm";
            parts.Add($"상자 {n}개 {made}개 (시도 {tries}: 조건 탈락 {rejDraw}, 놓기 전 탑 불안정 {rejBase}, 성공 실패 둘 다 없음 {rejSelect} [성공만 {allSucc}, 실패만 {allFail}], 놓기 전 탑 흔들림 {driftText})");
        }
        towerSummary = string.Join(", ", parts);
        return lines;
    }

    TowerScene DrawTower(int n)
    {
        var sc = new TowerScene { n = n, w = new float[n], h = new float[n], m = new float[n], x = new float[n] };
        sc.w[0] = U(bottomWidth, 0.01f); sc.h[0] = U(bottomHeight, 0.01f);
        for (int i = 1; i < n; i++) { sc.w[i] = U(upperWidth, 0.01f); sc.h[i] = U(upperHeight, 0.01f); }
        // 질량: 장면마다 최소 질량을 정하고 모든 상자를 [최소, 최소 × towerMassRatio] 안에서 뽑음 (버리지 않고 바로 맞춤)
        float mLo = U(towerMassBase, 0.1f);
        var mRange = new Vector2(mLo, mLo * towerMassRatio);
        for (int i = 0; i < n; i++) sc.m[i] = U(mRange, 0.1f);

        // 계단식: 장면마다 한 방향을 정하고, 아래 상자들을 그쪽으로 조금씩 밀어 쌓음
        float sign = rng.NextDouble() < 0.5 ? -1f : 1f;
        sc.x[0] = 0f;
        for (int i = 1; i < n - 1; i++)
            sc.x[i] = Mathf.Round((sc.x[i - 1] + sign * U(towerShift, 0.01f)) / 0.01f) * 0.01f;

        // 놓기 전 탑(0 ~ n-2)의 접촉면마다: 위 상자들의 무게중심이 받침 범위 안쪽에 있어야 함
        for (int j = 0; j < n - 2; j++)
        {
            float lo = Mathf.Max(sc.x[j] - sc.w[j] / 2f, sc.x[j + 1] - sc.w[j + 1] / 2f);
            float hi = Mathf.Min(sc.x[j] + sc.w[j] / 2f, sc.x[j + 1] + sc.w[j + 1] / 2f);
            if (hi - lo < 2f * towerMargin) return null;
            float sm = 0f, smx = 0f;
            for (int i = j + 1; i < n - 1; i++) { sm += sc.m[i]; smx += sc.m[i] * sc.x[i]; }
            float com = smx / sm;
            if (com < lo + towerMargin || com > hi - towerMargin) return null;
        }
        return sc;
    }

    // 위치 계산은 재생 도구와 같은 순서로 (아래부터 높이를 더해 감)
    List<Rigidbody> TowerBodies(Scene scene, TowerScene sc, int count, float topX, out Vector3[] starts)
    {
        var bodies = new List<Rigidbody>();
        starts = new Vector3[count];
        float baseY = 0f;
        for (int i = 0; i < count; i++)
        {
            bool isTop = i == sc.n - 1;
            float x = isTop ? topX : sc.x[i];
            var pos = new Vector3(x, baseY + sc.h[i] / 2f, 0f);
            var rb = Box(scene, new Vector3(sc.w[i], sc.h[i], boxDepth), sc.m[i], pos, isTop);
            rb.solverIterations = towerSolverIterations;
            rb.solverVelocityIterations = towerSolverVelocityIterations;
            bodies.Add(rb);
            starts[i] = pos;
            baseY += sc.h[i];
        }
        return bodies;
    }

    bool TowerBaseStable(TowerScene sc, out float drift)
    {
        var scene = NewScene();
        var phys = scene.GetPhysicsScene();
        Ground(scene);
        Vector3[] starts;
        var bodies = TowerBodies(scene, sc, sc.n - 1, 0f, out starts);
        float maxDisp = 0f;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            for (int i = 0; i < bodies.Count; i++) maxDisp = Mathf.Max(maxDisp, Vector3.Distance(bodies[i].position, starts[i]));
        }
        DisposeScene(scene);
        drift = maxDisp;
        return maxDisp <= towerSettleDisp;
    }

    SimResult SimTower(TowerScene sc, float topX)
    {
        var scene = NewScene();
        var phys = scene.GetPhysicsScene();
        Ground(scene);
        Vector3[] starts;
        var bodies = TowerBodies(scene, sc, sc.n, topX, out starts);
        float maxDisp = 0f, maxTilt = 0f;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        int landStep = Mathf.CeilToInt(0.05f / fixedStep);   // 3개짜리와 같음 (낙하 높이 0)
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (k < landStep) continue;
            for (int i = 0; i < bodies.Count; i++)
            {
                maxDisp = Mathf.Max(maxDisp, Vector3.Distance(bodies[i].position, starts[i]));
                maxTilt = Mathf.Max(maxTilt, Vector3.Angle(bodies[i].transform.up, Vector3.up));
            }
        }
        DisposeScene(scene);
        return new SimResult { success = maxDisp <= collapseDisp, contact = true, maxTilt = maxTilt, disp = maxDisp };
    }

    string TowerLine(string sid, int idx, TowerScene sc, Candidate cd)
    {
        var objs = new List<string>();
        float baseY = 0f;
        for (int i = 0; i < sc.n; i++)
        {
            bool isTop = i == sc.n - 1;
            string name = i == 0 ? "bottom" : isTop ? "top" : "middle_" + i;
            Vector3? pos = isTop ? (Vector3?)null : new Vector3(sc.x[i], baseY + sc.h[i] / 2f, 0f);
            objs.Add(Obj(name, "box", new Vector3(sc.w[i], sc.h[i], boxDepth), sc.m[i], pos, Vector3.zero));
            if (!isTop) baseY += sc.h[i];
        }
        float topY = baseY + sc.h[sc.n - 1] / 2f;
        string action = "{\"action_type\": \"place_top\", \"drop_pos\": " + Arr(new Vector3(cd.action, topY, 0f)) + "}";
        return Line(sid, idx, string.Join(", ", objs), action, cd);
    }

    // ---------------- 공통 ----------------
    // onePairPerScene면 필터를 통과한 성공 1개 + 실패 1개 (둘 중 하나라도 없으면 null)
    // 아니면 전부. 단 requireBothOutcomes면 필터를 통과한 성공과 실패가 둘 다 있는 장면만
    List<Candidate> Select(List<Candidate> cands)
    {
        if (!onePairPerScene)
        {
            if (cands.Count == 0) return null;
            if (requireBothOutcomes
                && (!cands.Exists(c => c.passed && c.r.success) || !cands.Exists(c => c.passed && !c.r.success)))
                return null;
            return cands;
        }
        int si = cands.FindIndex(c => c.passed && c.r.success);
        int fi = cands.FindIndex(c => c.passed && !c.r.success);
        if (si < 0 || fi < 0) return null;
        return si < fi ? new List<Candidate> { cands[si], cands[fi] } : new List<Candidate> { cands[fi], cands[si] };
    }

    // Start() 안에서는 UnloadSceneAsync가 끝나지 않아 시뮬레이션용 씬이 수천 개 쌓이며 Unity가 멈출 수 있음.
    // 물체를 바로 지워 메모리를 비우고, 빈 씬만 비동기로 내림 (계산이 끝난 뒤라 결과에는 영향 없음)
    void DisposeScene(Scene scene)
    {
        foreach (var go in scene.GetRootGameObjects()) DestroyImmediate(go);
        SceneManager.UnloadSceneAsync(scene);
    }

    Scene NewScene()
    {
        return SceneManager.CreateScene($"gen_{simCounter++}", new CreateSceneParameters(LocalPhysicsMode.Physics3D));
    }

    void Ground(Scene scene)
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        g.transform.localScale = new Vector3(4f, 0.1f, 2f);
        g.transform.position = new Vector3(0.5f, -0.05f, 0f);
        SceneManager.MoveGameObjectToScene(g, scene);
    }

    Rigidbody Box(Scene scene, Vector3 size, float mass, Vector3 pos, bool ccd)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.transform.localScale = size;
        go.transform.position = pos;
        SceneManager.MoveGameObjectToScene(go, scene);
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = mass;
        if (ccd) rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
        return rb;
    }

    float U(Vector2 r, float step)
    {
        float v = r.x + (float)rng.NextDouble() * (r.y - r.x);
        return Mathf.Round(v / step) * step;
    }

    string Line(string sid, int idx, string objects, string action, Candidate cd, string extra = "")
    {
        return "{\"scene_id\": \"" + sid + "\", \"sample_id\": \"" + sid + "_a" + idx + "\", "
             + "\"scene\": {\"objects\": [" + objects + "]}, "
             + "\"action\": " + action + ", "
             + "\"engine_result\": {\"is_success\": " + B(cd.r.success)
             + ", \"max_tilt\": " + F(cd.r.maxTilt)
             + ", \"displacement\": " + F(cd.r.disp)
             + ", \"filter_passed\": " + B(cd.passed) + extra + "}}";
    }

    string Obj(string name, string shape, Vector3 size, float? mass, Vector3? pos, Vector3 rot)
    {
        return "{\"name\": \"" + name + "\", \"shape\": \"" + shape + "\", \"size\": " + Arr(size)
             + ", \"mass\": " + (mass.HasValue ? F(mass.Value) : "null")
             + ", \"position\": " + (pos.HasValue ? Arr(pos.Value) : "null")
             + ", \"rotation\": " + Arr(rot)
             + ", \"friction\": " + F(friction) + "}";
    }

    static string Arr(Vector3 v) { return "[" + F(v.x) + ", " + F(v.y) + ", " + F(v.z) + "]"; }
    static string F(float v) { return v == 0f ? "0" : v.ToString("0.####", CultureInfo.InvariantCulture); }
    static string B(bool b) { return b ? "true" : "false"; }
}
