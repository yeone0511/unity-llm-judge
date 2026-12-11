using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// 경사로에서 공을 굴려 상자 탑에 부딪히게 하고, 탑이 넘어지는지 확인하는 테스트.
// 설정 조합마다 공 출발 위치를 ±1cm 흔들어 보고(robustness), 같은 설정을 2번씩 돌려 재현성도 확인.
public class RollReproTest : MonoBehaviour
{
    [Header("경사로 (아래 끝이 x=0, 왼쪽이 높음)")]
    public float rampLength = 0.6f;
    public float rampThickness = 0.02f;
    public float rampWidth = 0.3f;
    public float[] rampHeights = { 0.05f, 0.15f, 0.30f };

    [Header("공")]
    public float ballRadius = 0.05f;
    public float[] ballMasses = { 0.1f, 0.5f, 2.0f };

    [Header("탑 (상자를 똑바로 쌓음)")]
    public Vector3 towerBoxSize = new Vector3(0.10f, 0.10f, 0.10f);
    public int towerCount = 3;
    public float[] towerBoxMasses = { 0.2f, 1.0f };
    public float[] towerDistances = { 0.3f, 0.8f }; // 경사로 끝(x=0)에서 탑 앞면까지 (m)

    [Header("흔들어 보기와 반복")]
    public float[] perturbs = { -0.01f, 0f, 0.01f }; // 공 출발 위치를 경사 방향으로 ±1cm
    public int runs = 2;

    [Header("시뮬레이션과 판정")]
    public float simSeconds = 5f;
    public float fixedStep = 0.01f;
    public float dropThreshold = 0.05f;    // 맨 위 상자가 5cm 이상 내려가면 넘어짐
    public float tiltThresholdDeg = 20f;   // 탑 상자 중 하나라도 20도 이상 기울면 넘어짐

    int sceneCounter = 0;

    struct TrialResult { public bool contact; public float topDrop; public float maxTilt; public string result;
                         public float ballSpeed; public float towerDx; }

    void Start()
    {
        var sb = new StringBuilder("ramp_h,ball_mass,box_mass,distance,perturb,run,contact,ball_speed,tower_dx,top_drop,max_tilt,result\n");
        foreach (float h in rampHeights)
        foreach (float bm in ballMasses)
        foreach (float tm in towerBoxMasses)
        foreach (float d in towerDistances)
        foreach (float p in perturbs)
        for (int r = 0; r < runs; r++)
        {
            var res = RunTrial(h, bm, tm, d, p);
            sb.AppendLine($"{h:F2},{bm:F2},{tm:F2},{d:F2},{p:F3},{r},{(res.contact ? 1 : 0)},{res.ballSpeed:F3},{res.towerDx:F3},{res.topDrop:F4},{res.maxTilt:F1},{res.result}");
        }
        string path = Path.Combine(Application.dataPath, "../roll_test.csv");
        File.WriteAllText(path, sb.ToString());
        Debug.Log($"저장: {path}");
    }

    TrialResult RunTrial(float rampH, float ballMass, float boxMass, float distance, float perturb)
    {
        var scene = SceneManager.CreateScene($"roll_{sceneCounter++}",
            new CreateSceneParameters(LocalPhysicsMode.Physics3D));
        var phys = scene.GetPhysicsScene();

        // 바닥 (윗면 y=0)
        var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ground.transform.localScale = new Vector3(4f, 0.1f, 2f);
        ground.transform.position = new Vector3(0.5f, -0.05f, 0f);
        SceneManager.MoveGameObjectToScene(ground, scene);

        // 경사로
        float theta = Mathf.Asin(Mathf.Clamp(rampH / rampLength, 0f, 1f));
        float c = Mathf.Cos(theta), s = Mathf.Sin(theta);
        Vector3 up = new Vector3(s, c, 0f);    // 경사면 바깥쪽 방향
        Vector3 down = new Vector3(c, -s, 0f); // 경사를 따라 내려가는 방향
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, scene);

        // 공 (경사로 위쪽 끝 근처에서 출발)
        float startAlong = rampLength - 0.05f + perturb;
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * ballRadius * 2f;
        ball.transform.position = -down * startAlong + up * ballRadius;
        SceneManager.MoveGameObjectToScene(ball, scene);
        var brb = ball.AddComponent<Rigidbody>();
        brb.mass = ballMass;
        // Unity 기본 최대 회전속도(버전에 따라 7 rad/s)가 반지름 5cm 공의 굴러가는 속도를 0.35m/s로 묶어 버림. 제한을 풀어 줌.
        brb.maxAngularVelocity = 1000f;
        brb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        // 탑
        var tower = new List<Rigidbody>();
        var startPos = new List<Vector3>();
        float tx = distance + towerBoxSize.x / 2f;
        for (int i = 0; i < towerCount; i++)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.transform.localScale = towerBoxSize;
            go.transform.position = new Vector3(tx, towerBoxSize.y * (i + 0.5f), 0f);
            SceneManager.MoveGameObjectToScene(go, scene);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = boxMass;
            rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
            tower.Add(rb);
            startPos.Add(rb.position);
        }

        bool contact = false;
        float maxTilt = 0f;
        float ballSpeed = 0f; // 탑에 닿기 직전까지의 최고 속도 (m/s)
        Vector3 prevBall = brb.position;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (!contact) ballSpeed = Mathf.Max(ballSpeed, (brb.position - prevBall).magnitude / fixedStep);
            prevBall = brb.position;
            // 공이 탑 앞면에 닿았는지 (탑이 쌓일 때 생기는 미세한 움직임과 구분하려고 공 위치로 판정)
            if (brb.position.x + ballRadius >= distance - 0.005f) contact = true;
            foreach (var rb in tower)
                maxTilt = Mathf.Max(maxTilt, Vector3.Angle(rb.transform.up, Vector3.up));
        }
        float topDrop = startPos[towerCount - 1].y - tower[towerCount - 1].position.y;
        float towerDx = 0f; // 탑 상자 중 가장 많이 밀려난 거리 (m)
        for (int i = 0; i < towerCount; i++)
            towerDx = Mathf.Max(towerDx, Mathf.Abs(tower[i].position.x - startPos[i].x));

        string result = !contact ? "no_contact"
            : (topDrop > dropThreshold || maxTilt > tiltThresholdDeg) ? "topple" : "stand";

        SceneManager.UnloadSceneAsync(scene);
        return new TrialResult { contact = contact, topDrop = topDrop, maxTilt = maxTilt, result = result,
                                 ballSpeed = ballSpeed, towerDx = towerDx };
    }
}
