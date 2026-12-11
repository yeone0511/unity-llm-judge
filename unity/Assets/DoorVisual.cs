using UnityEngine;

/// <summary>
/// 문·서랍이 열리고 닫히는 연출 (판정과는 무관)
/// - 문(Rotate): 문 끝(경첩)을 축으로 회전
/// - 서랍(Slide): 앞으로 빠져나옴
/// </summary>
public class DoorVisual : MonoBehaviour
{
    public enum Mode { Rotate, Slide }
    public Mode mode = Mode.Rotate;

    [Header("문 (Rotate)")]
    public float openAngle = 90f;          // 반대로 열리면 -90
    public bool hingeAtEdge = true;        // 문 끝을 축으로 회전 (끄면 가운데 축)
    public bool hingeOtherSide = false;    // 경첩을 반대쪽 끝으로

    [Header("서랍 (Slide)")]
    public Vector3 slideOffset = new Vector3(0, 0, 0.5f);   // 빠져나오는 방향·거리

    public float speed = 3f;

    Vector3 closedPos, hinge, slideOpenPos;
    Quaternion closedRot;
    float angle;
    bool isOpen;

    void Awake()
    {
        closedPos = transform.position;
        closedRot = transform.rotation;

        // 문의 가로 방향(수평으로 더 긴 쪽)과 그 절반 길이 → 경첩 위치
        Vector3 s = transform.lossyScale;
        Vector3 dir;
        float half;
        if (Mathf.Abs(s.z) >= Mathf.Abs(s.x)) { dir = transform.forward; half = Mathf.Abs(s.z) / 2f; }
        else                                  { dir = transform.right;   half = Mathf.Abs(s.x) / 2f; }
        if (hingeOtherSide) dir = -dir;

        hinge = hingeAtEdge ? closedPos - dir * half : closedPos;
        slideOpenPos = closedPos + transform.rotation * slideOffset;
    }

    public void SetOpen(bool open) => isOpen = open;

    void Update()
    {
        if (mode == Mode.Rotate)
        {
            angle = Mathf.Lerp(angle, isOpen ? openAngle : 0f, Time.deltaTime * speed);
            Quaternion r = Quaternion.Euler(0, angle, 0);
            transform.position = hinge + r * (closedPos - hinge);   // 경첩을 중심으로 돌림
            transform.rotation = r * closedRot;
        }
        else
        {
            transform.position = Vector3.Lerp(
                transform.position, isOpen ? slideOpenPos : closedPos, Time.deltaTime * speed);
        }
    }
}
