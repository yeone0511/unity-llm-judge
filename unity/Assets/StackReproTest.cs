using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.SceneManagement;

public class StackReproTest : MonoBehaviour
{
    [Header("상자 크기 (가로, 높이, 세로, m)와 질량 (kg)")]
    public Vector3 baseSize = new Vector3(0.40f, 0.20f, 0.30f);
    public Vector3 topSize  = new Vector3(0.30f, 0.15f, 0.30f);
    public float baseMass = 2f, topMass = 1f;

    [Header("어긋남 범위")]
    public float offsetStart = 0f, offsetEnd = 0.30f, offsetStep = 0.01f;
    public int runsPerOffset = 5;

    [Header("시뮬레이션")]
    public float simSeconds = 3f;
    public float fixedStep = 0.02f;
    public float collapseThreshold = 0.02f; // 2cm 이상 움직이면 무너짐

    int sceneCounter = 0;

    void Start()
    {
        var sb = new StringBuilder("offset,run,max_disp,result\n");
        for (float off = offsetStart; off <= offsetEnd + 1e-6f; off += offsetStep)
        {
            for (int r = 0; r < runsPerOffset; r++)
            {
                float d = RunTrial(off);
                string result = d > collapseThreshold ? "collapse" : "stay";
                sb.AppendLine($"{off:F3},{r},{d:F5},{result}");
            }
        }
        string path = Path.Combine(Application.dataPath, "../repro_test.csv");
        File.WriteAllText(path, sb.ToString());
        Debug.Log($"저장: {path}");
    }

    float RunTrial(float offsetX)
    {
        // 시도마다 새 물리 장면 (본 장면과 분리)
        var scene = SceneManager.CreateScene($"trial_{sceneCounter++}",
            new CreateSceneParameters(LocalPhysicsMode.Physics3D));
        var phys = scene.GetPhysicsScene();

        var ground = GameObject.CreatePrimitive(PrimitiveType.Cube);
        ground.transform.localScale = new Vector3(2f, 0.1f, 2f);
        ground.transform.position = new Vector3(0f, -0.05f, 0f);
        SceneManager.MoveGameObjectToScene(ground, scene);

        var bottom = Spawn(scene, baseSize, baseMass, new Vector3(0f, baseSize.y / 2f, 0f));
        var top = Spawn(scene, topSize, topMass, new Vector3(offsetX, baseSize.y + topSize.y / 2f, 0f));

        var bodies = new List<Rigidbody> { bottom, top };
        var startPos = new List<Vector3>();
        foreach (var rb in bodies) startPos.Add(rb.position);

        float maxDisp = 0f;
        int steps = Mathf.RoundToInt(simSeconds / fixedStep);
        for (int i = 0; i < steps; i++)
        {
            phys.Simulate(fixedStep);
            for (int k = 0; k < bodies.Count; k++)
                maxDisp = Mathf.Max(maxDisp, Vector3.Distance(bodies[k].position, startPos[k]));
        }

        SceneManager.UnloadSceneAsync(scene);
        return maxDisp;
    }

    Rigidbody Spawn(Scene scene, Vector3 size, float mass, Vector3 pos)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.transform.localScale = size;
        go.transform.position = pos;
        SceneManager.MoveGameObjectToScene(go, scene);
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = mass;
        return rb;
    }
}