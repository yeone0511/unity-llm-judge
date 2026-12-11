using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 에이전트의 '현재 상태'를 담는 스크립트.
/// mock의 self.agent = {"room": ..., "near": ..., "holding": [...]} 와 같은 역할.
/// </summary>
public class AgentState : MonoBehaviour
{
    public string room = "room_A";                       // 지금 있는 방
    public string near;                                  // 지금 앞에 서 있는 물건
    public List<string> holding = new List<string>();    // 들고 있는 물건들

    public float carryLimit = 10f;
}
