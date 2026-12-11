using UnityEngine;

/// <summary>
/// 물건의 '현재 상태'를 담는 스크립트.
/// mock의 objects["door_1"] = {"locked": true, ...} 와 같은 역할.
/// 초기값은 reset이, 변화는 step이 코드로 바꾼다. (Inspector 값은 기본값 / 확인용)
/// </summary>
public class EnvObject : MonoBehaviour
{
    public enum Kind { Door, Drawer, Key, Item, Furniture,Obstacle }

    [Header("기본 정보")]
    public Kind kind;
    public string room;          // 들어 있는 방 (문은 비워둠)

    [Header("문·서랍 상태")]
    public bool locked;          // 문만 사용
    public bool open;            // 문·서랍
    public string keyId;         // 문만 사용: 맞는 열쇠 ID (예: key_1)
    public string[] connects;    // 문만 사용: 잇는 두 방 (예: room_A, room_B)

    [Header("물건 상태")]
    public string onPlace;       // 올려진 가구 ID (예: table_1)
    public string inPlace;       // 들어간 서랍 ID (예: drawer_1)
    public bool held;            // 에이전트가 들고 있는지

    [Header("v3 속성")]
    public float weight = 0f;      // 들 수 있는 물건만 (kg)
    public float width = 0f;       // 물건·문·서랍 (m)
    public int zone = 0;           // 0 = 구역 없음, 1·2 = 장애물로 나뉜 구역

    /// 오브젝트 이름이 곧 약속 문서의 ID
    public string Id => gameObject.name;

    [Header("장애물")]
    public string label = "";
    public float gap = 0f;
    public int[] between = new int[0];

    [Header("문 구역 (connects 순서대로, 0 = 구역 없음)")]
    public int[] connectZones = new int[0];
}
