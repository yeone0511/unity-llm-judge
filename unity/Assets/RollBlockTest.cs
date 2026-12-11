using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

// 경사로에서 공을 굴려 세워 둔 블록(도미노 같은 직육면체 하나)에 부딪히게 하고, 블록이 넘어가는지 확인.
// 블록 두께, 높이, 무게와 공 무게, 경사 높이를 바꿔 가며 넘어짐과 버팀이 섞이는 구간을 찾는 용도.
public class RollBlockTest : MonoBehaviour
{
    [Header("경사로 (아래 끝이 x=0, 왼쪽이 높음)")]
    public float rampLength = 0.6f;
    public float rampThickness = 0.02f;
    public float rampWidth = 0.3f;
    public float[] rampHeights = { 0.05f, 0.15f, 0.30f };

    [Header("공")]
    public float ballRadius = 0.05f;
    public float[] ballMasses = { 0.1f, 0.5f, 2.0f };

    [Header("블록 (x 방향 두께, y 방향 높이, z 방향 폭 0.1 고정)")]
    public float[] blockThicknesses = { 0.03f, 0.05f, 0.08f };
    public float[] blockHeights = { 0.15f, 0.30f };
    public float[] blockMasses = { 0.2f, 1.0f };
    public float blockDepth = 0.10f;
    public float distance = 0.3f; // 경사로 끝(x=0)에서 블록 앞면까지 (m). 지난 테스트에서 0.3과 0.8 차이가 없었음

    [Header("흔들어 보기와 반복")]
    public float[] perturbs = { -0.01f, 0f, 0.01f }; // 공 출발 위치를 경사 방향으로 ±1cm
    public int runs = 1; // 재현성은 지난 두 테스트에서 확인됨

    [Header("시뮬레이션과 판정")]
    public float simSeconds = 5f;
    public float fixedStep = 0.01f;
    public float toppleDeg = 45f; // 끝났을 때 블록이 45도 넘게 기울어 있으면 넘어짐

    int sceneCounter = 0;

    void Start()
    {
        var sb = new StringBuilder("ramp_h,ball_mass,block_t,block_h,block_mass,perturb,run,contact,ball_speed,block_dx,max_tilt,final_tilt,result\n");
        foreach (float h in rampHeights)
        foreach (float bm in ballMasses)
        foreach (float t in blockThicknesses)
        foreach (float bh in blockHeights)
        foreach (float m in blockMasses)
        foreach (float p in perturbs)
        for (int r = 0; r < runs; r++)
        {
            string row = RunTrial(h, bm, t, bh, m, p);
            sb.AppendLine($"{h:F2},{bm:F2},{t:F2},{bh:F2},{m:F2},{p:F3},{r},{row}");
        }
        string path = Path.Combine(Application.dataPath, "../roll_block_test.csv");
        File.WriteAllText(path, sb.ToString());
        Debug.Log($"저장: {path}");
    }

    string RunTrial(float rampH, float ballMass, float thick, float height, float blockMass, float perturb)
    {
        var scene = SceneManager.CreateScene($"rollblock_{sceneCounter++}",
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
        Vector3 up = new Vector3(s, c, 0f);
        Vector3 down = new Vector3(c, -s, 0f);
        var ramp = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ramp.transform.localScale = new Vector3(rampLength, rampThickness, rampWidth);
        ramp.transform.rotation = Quaternion.Euler(0f, 0f, -theta * Mathf.Rad2Deg);
        ramp.transform.position = -down * (rampLength / 2f) - up * (rampThickness / 2f);
        SceneManager.MoveGameObjectToScene(ramp, scene);

        // 공
        float startAlong = rampLength - 0.05f + perturb;
        var ball = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        ball.transform.localScale = Vector3.one * ballRadius * 2f;
        ball.transform.position = -down * startAlong + up * ballRadius;
        SceneManager.MoveGameObjectToScene(ball, scene);
        var brb = ball.AddComponent<Rigidbody>();
        brb.mass = ballMass;
        brb.maxAngularVelocity = 1000f; // 기본 회전속도 제한 때문에 공이 느려지는 문제 방지
        brb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

        // 블록
        var block = GameObject.CreatePrimitive(PrimitiveType.Cube);
        block.transform.localScale = new Vector3(thick, height, blockDepth);
        block.transform.position = new Vector3(distance + thick / 2f, height / 2f, 0f);
        SceneManager.MoveGameObjectToScene(block, scene);
        var krb = block.AddComponent<Rigidbody>();
        krb.mass = blockMass;
        krb.collisionDetectionMode = CollisionDetectionMode.Continuous;
        Vector3 blockStart = krb.position;

        bool contact = false;
        float maxTilt = 0f, ballSpeed = 0f;
        Vector3 prevBall = brb.position;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        for (int k = 0; k < steps; k++)
        {
            phys.Simulate(fixedStep);
            if (!contact) ballSpeed = Mathf.Max(ballSpeed, (brb.position - prevBall).magnitude / fixedStep);
            prevBall = brb.position;
            if (brb.position.x + ballRadius >= distance - 0.005f) contact = true;
            maxTilt = Mathf.Max(maxTilt, Vector3.Angle(block.transform.up, Vector3.up));
        }
        float finalTilt = Vector3.Angle(block.transform.up, Vector3.up);
        float blockDx = krb.position.x - blockStart.x;

        string result = !contact ? "no_contact" : (finalTilt > toppleDeg ? "topple" : "stand");

        SceneManager.UnloadSceneAsync(scene);
        return $"{(contact ? 1 : 0)},{ballSpeed:F3},{blockDx:F3},{maxTilt:F1},{finalTilt:F1},{result}";
    }
}
