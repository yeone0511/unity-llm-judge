using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 오브젝트 위에 ID 이름표 표시 (door_1, table_2, key_1 …) — 판정과 무관
/// 빈 오브젝트(예: "HUD")에 붙이면 됨. Game 뷰에서만 보임
/// 이름표는 화면에서 물건 그림의 위쪽 바깥에 붙음 (위에서 내려다보는 카메라에서도 겹치지 않게)
/// </summary>
public class ObjectLabels : MonoBehaviour
{
    public bool show = true;
    [Range(0.3f, 2f)] public float scale = 0.6f;
    public bool showItems = true;        // 열쇠·상자 같은 물건
    public bool showPlaces = true;       // 문·서랍·가구·장애물
    [Tooltip("화면에서 물건 그림 위쪽으로 띄울 간격 (픽셀, 1080p 기준)")]
    public float screenGap = 8f;

    readonly List<EnvObject> targets = new List<EnvObject>();
    readonly Vector3[] corners = new Vector3[8];
    float nextRefresh;
    Texture2D bg;

    void OnGUI()
    {
        if (!show) return;
        var cam = Camera.main;
        if (cam == null) return;

        if (Time.time >= nextRefresh)   // 새로 생긴 물건(key_2 등)·숨긴 물건 반영
        {
            targets.Clear();
            targets.AddRange(FindObjectsByType<EnvObject>(FindObjectsSortMode.None));
            nextRefresh = Time.time + 1f;
        }
        if (bg == null) { bg = new Texture2D(1, 1); bg.SetPixel(0, 0, Color.white); bg.Apply(); }

        float s = Screen.height / 1080f;
        var style = new GUIStyle(GUI.skin.label)
        {
            fontSize = Mathf.Max(10, Mathf.RoundToInt(22 * s * scale)),
            alignment = TextAnchor.MiddleCenter,
            wordWrap = false
        };
        style.normal.textColor = Color.white;

        foreach (var o in targets)
        {
            if (o == null || !o.isActiveAndEnabled) continue;
            bool isItem = o.kind == EnvObject.Kind.Key || o.kind == EnvObject.Kind.Item;
            if (isItem && !showItems) continue;
            if (!isItem && !showPlaces) continue;

            var r = o.GetComponentInChildren<Renderer>();
            if (r == null) continue;

            // 물건 상자(bounds)의 8개 꼭짓점을 화면에 투영 → 화면에서의 윗변과 가운데
            var b = r.bounds;
            int k = 0;
            for (int x = 0; x < 2; x++)
                for (int y = 0; y < 2; y++)
                    for (int z = 0; z < 2; z++)
                        corners[k++] = cam.WorldToScreenPoint(new Vector3(
                            x == 0 ? b.min.x : b.max.x, y == 0 ? b.min.y : b.max.y, z == 0 ? b.min.z : b.max.z));
            float minX = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            bool visible = false;
            foreach (var c in corners)
            {
                if (c.z <= 0f) continue;
                visible = true;
                minX = Mathf.Min(minX, c.x); maxX = Mathf.Max(maxX, c.x); maxY = Mathf.Max(maxY, c.y);
            }
            if (!visible) continue;

            var content = new GUIContent(o.Id);
            Vector2 size = style.CalcSize(content) + new Vector2(8 * s, 2 * s);
            float cx = (minX + maxX) / 2f;
            float topGui = Screen.height - maxY;   // 화면 좌표 → GUI 좌표 (위가 0)
            var rect = new Rect(cx - size.x / 2f, topGui - size.y - screenGap * s, size.x, size.y);

            var old = GUI.color;
            GUI.color = isItem ? new Color(0.1f, 0.1f, 0.35f, 0.75f) : new Color(0f, 0f, 0f, 0.6f);
            GUI.DrawTexture(rect, bg);
            GUI.color = old;
            GUI.Label(rect, content, style);
        }
    }
}
