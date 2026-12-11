using UnityEngine;
using UnityEngine.SceneManagement;

// llm_roll_check.py의 장면 1~12를 화면으로 다시 보는 스크립트 (사전 점검의 재생 확인용).
// RollBlockTest와 똑같은 방식(별도 물리 씬, 0.01초 간격, 같은 생성 순서, perturb 0)으로 시뮬레이션하므로
// 장면이 끝날 때 콘솔에 찍히는 값이 roll_block_test.csv와 같아야 함.
public class RollBlockReplay : MonoBehaviour
{
    [Header("볼 장면 (llm_roll_check.py의 장면 번호)")]
    [Range(1, 12)] public int sceneNumber = 1;

    [Header("재생")]
    [Range(0.05f, 2f)] public float playbackSpeed = 0.25f; // 1이면 실제 속도, 0.25면 4배 느리게
    public bool autoLoop = true;      // 끝나면 2초 뒤 다시 재생
    public bool setupCamera = true;   // 옆에서 보는 위치로 메인 카메라를 옮김 (Play 중에만 바뀜)

    struct Preset
    {
        public float rampH, ballMass, blockT, blockH, blockMass, csvDx, csvFinalTilt;
        public string csvResult;
        public Preset(float rampH, float ballMass, float blockT, float blockH, float blockMass,
                      string csvResult, float csvDx, float csvFinalTilt)
        {
            this.rampH = rampH; this.ballMass = ballMass; this.blockT = blockT; this.blockH = blockH;
            this.blockMass = blockMass; this.csvResult = csvResult; this.csvDx = csvDx; this.csvFinalTilt = csvFinalTilt;
        }
    }

    // (경사 높이, 공 질량, 블록 두께, 블록 높이, 블록 질량, CSV 결과, CSV block_dx, CSV final_tilt) - roll_block_test.csv의 perturb 0 줄
    static readonly Preset[] presets =
    {
        new Preset(0.30f, 2.0f, 0.08f, 0.15f, 0.2f, "stand", 0.070f, 0.0f),   // 1
        new Preset(0.30f, 2.0f, 0.08f, 0.15f, 1.0f, "topple", 0.124f, 90.0f), // 2
        new Preset(0.15f, 2.0f, 0.08f, 0.15f, 0.2f, "stand", 0.049f, 0.0f),   // 3
        new Preset(0.15f, 2.0f, 0.08f, 0.15f, 1.0f, "topple", 0.122f, 90.0f), // 4
        new Preset(0.05f, 2.0f, 0.08f, 0.30f, 1.0f, "stand", 0.003f, 0.0f),   // 5
        new Preset(0.15f, 2.0f, 0.08f, 0.30f, 1.0f, "topple", 0.206f, 90.0f), // 6
        new Preset(0.30f, 0.1f, 0.03f, 0.15f, 1.0f, "stand", 0.000f, 0.0f),   // 7
        new Preset(0.30f, 0.5f, 0.03f, 0.15f, 1.0f, "topple", 0.092f, 90.0f), // 8
        new Preset(0.30f, 0.1f, 0.03f, 0.30f, 0.2f, "topple", 0.175f, 90.0f), // 9
        new Preset(0.30f, 0.1f, 0.08f, 0.30f, 0.2f, "stand", 0.003f, 0.0f),   // 10
        new Preset(0.30f, 2.0f, 0.03f, 0.30f, 0.2f, "topple", 0.214f, 90.0f), // 11
        new Preset(0.05f, 0.1f, 0.08f, 0.15f, 1.0f, "stand", 0.000f, 0.0f),   // 12
    };

    // RollBlockTest와 같은 값
    const float rampLength = 0.6f, rampThickness = 0.02f, rampWidth = 0.3f;
    const float ballRadius = 0.05f, blockDepth = 0.10f, distance = 0.3f;
    const float fixedStep = 0.01f, simSeconds = 5f, toppleDeg = 45f;

    Scene simScene;
    PhysicsScene phys;
    Rigidbody blockRb;
    Vector3 blockStart;
    int shownScene = 0, sceneCounter = 0, stepCount = 0, totalSteps = 0;
    float acc, maxTilt, waitAfter;
    bool done, restartRequested;

    void Start()
    {
        if (setupCamera) SetupCamera();
        totalSteps = Mathf.RoundToInt(simSeconds / fixedStep);
        Restart();
    }

    void Update()
    {
        if (restartRequested || sceneNumber != shownScene)
        {
            restartRequested = false;
            Restart();
            return;
        }

        if (!done)
        {
            // 화면 시간에 맞춰 0.01초짜리 물리 스텝을 진행 (playbackSpeed로 느리게 볼 수 있음)
            acc += Time.deltaTime * playbackSpeed;
            while (acc >= fixedStep && !done)
            {
                phys.Simulate(fixedStep);
                acc -= fixedStep;
                stepCount++;
                maxTilt = Mathf.Max(maxTilt, Vector3.Angle(blockRb.transform.up, Vector3.up));
                if (stepCount >= totalSteps) Finish();
            }
        }
        else if (autoLoop)
        {
            waitAfter += Time.deltaTime;
            if (waitAfter > 2f) Restart();
        }
    }

    void Restart()
    {
        if (simScene.IsValid() && simScene.isLoaded) SceneManager.UnloadSceneAsync(simScene);
        shownScene = sceneNumber;
        var p = presets[shownScene - 1];

        simScene = SceneManager.CreateScene($"replay_{sceneCounter++}",
            new CreateSceneParameters(LocalPhysicsMode.Physics3D));
        phys = simScene.GetPhysicsScene();

        // 아래 생성 순서와 값은 RollBlockTest.RunTrial과 같게 유지 (perturb 0)
        // 바닥 (윗면 y=0)
        var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ground.transform.localScale = new Vector3(4f, 0.1f, 2f);
        ground.transform.position = new Vector3(0.5f, -0.05f, 0f);
        SceneManager.MoveGameObjectToScene(ground, simScene);
        Paint(ground, new Color(0.85f, 0.85f, 0.85f));

        // 경사로
        float theta = Mathf.Asin(Mathf.Clamp(p.rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f);
        Vector3 down = new Vector3(c, -s, 0f);
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, simScene);
        Paint(ramp, new Color(0.45f, 0.45f, 0.45f));

        // 공 (빨강)
        float startAlong = rampLength - 0.05f;
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * ballRadius * 2f;
        ball.transform.position = -down * startAlong + up * ballRadius;
        SceneManager.MoveGameObjectToScene(ball, simScene);
        var brb = ball.AddComponent<Rigidbody>();
        brb.mass = p.ballMass;
        brb.maxAngularVelocity = 1000f;
        brb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        Paint(ball, new Color(0.9f, 0.2f, 0.2f));

        // 블록 (파랑)
        var block = GameObject.CreatePrimitive(PrimitiveType.Cube);
        block.transform.localScale = new Vector3(p.blockT, p.blockH, blockDepth);
        block.transform.position = new Vector3(distance + p.blockT / 2f, p.blockH / 2f, 0f);
        SceneManager.MoveGameObjectToScene(block, simScene);
        blockRb = block.AddComponent<Rigidbody>();
        blockRb.mass = p.blockMass;
        blockRb.collisionDetectionMode = CollisionDetectionMode.Continuous;
        blockStart = blockRb.position;
        Paint(block, new Color(0.2f, 0.4f, 0.9f));

        acc = 0f; maxTilt = 0f; waitAfter = 0f; stepCount = 0; done = false;
    }

    void Finish()
    {
        done = true;
        var p = presets[shownScene - 1];
        float finalTilt = Vector3.Angle(blockRb.transform.up, Vector3.up);
        float dx = blockRb.position.x - blockStart.x;
        string result = finalTilt > toppleDeg ? "topple" : "stand";
        bool same = result == p.csvResult
                    && Mathf.Abs(dx - p.csvDx) < 0.002f
                    && Mathf.Abs(finalTilt - p.csvFinalTilt) < 0.5f;
        Debug.Log($"[장면 {shownScene}] 재생: {result}, block_dx {dx:F3}, final_tilt {finalTilt:F1}, max_tilt {maxTilt:F1} | " +
                  $"CSV: {p.csvResult}, block_dx {p.csvDx:F3}, final_tilt {p.csvFinalTilt:F1} | " +
                  (same ? "CSV와 같음" : "CSV와 다름"));
    }

    void OnGUI()
    {
        if (shownScene < 1) return;
        var p = presets[shownScene - 1];
        GUI.Box(new Rect(5, 5, 780, 78), GUIContent.none);
        GUI.Label(new Rect(15, 10, 770, 22),
            $"Scene {shownScene}   ramp {p.rampH:F2} m   ball {p.ballMass:F1} kg   " +
            $"block {p.blockT:F2} x {p.blockH:F2} m, {p.blockMass:F1} kg   |   engine (csv): {p.csvResult}");
        GUI.Label(new Rect(15, 30, 770, 22),
            $"t = {stepCount * fixedStep:F2} s   speed x{playbackSpeed:F2}" + (done ? "   [done]" : ""));
        if (GUI.Button(new Rect(15, 54, 60, 24), "Prev")) sceneNumber = Mathf.Max(1, sceneNumber - 1);
        if (GUI.Button(new Rect(80, 54, 60, 24), "Replay")) restartRequested = true;
        if (GUI.Button(new Rect(145, 54, 60, 24), "Next")) sceneNumber = Mathf.Min(presets.Length, sceneNumber + 1);
        if (GUI.Button(new Rect(225, 54, 50, 24), "x1")) playbackSpeed = 1f;
        if (GUI.Button(new Rect(280, 54, 60, 24), "x0.25")) playbackSpeed = 0.25f;
    }

    void SetupCamera()
    {
        var cam = Camera.main;
        if (cam == null)
        {
            var go = new GameObject("ReplayCamera");
            go.tag = "MainCamera";
            cam = go.AddComponent<Camera>();
        }
        // 공이 굴러오는 방향과 수직인 옆에서 봄 (왼쪽이 경사로, 오른쪽이 블록)
        cam.transform.position = new Vector3(0f, 0.2f, -0.95f);
        cam.transform.rotation = Quaternion.Euler(6f, 0f, 0f);
        cam.nearClipPlane = 0.01f;
    }

    // 기본 렌더 파이프라인(_Color)과 URP, HDRP(_BaseColor) 모두에서 색이 바뀌도록
    static void Paint(GameObject go, Color color)
    {
        var mat = go.GetComponent<Renderer>().material;
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
    }
}
