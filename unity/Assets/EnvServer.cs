using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets; 
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

/// - reset / step / validate 메시지는 EnvManager에게 넘겨서 처리
/// <summary>
/// Python과 JSON을 주고받는 통신 서버.
/// - 메시지는 "한 줄에 JSON 하나" 형식
/// - 통신은 별도 스레드에서 받고, 실제 처리는 Unity 메인 스레드(Update)에서 함
///   (Unity 오브젝트는 메인 스레드에서만 건드릴 수 있기 때문)
/// - reset / step 메시지는 EnvManager에게 넘겨서 처리
/// </summary>
public class EnvServer : MonoBehaviour
{
    public int port = 5055;
    public EnvManager manager;   // 비워두면 씬에서 자동으로 찾음

    TcpListener listener;
    Thread thread;
    volatile bool running;

    // 통신 스레드 → 메인 스레드로 받은 메시지 전달
    readonly ConcurrentQueue<string> requests = new ConcurrentQueue<string>();
    // 메인 스레드 → 통신 스레드로 처리 결과 전달
    readonly BlockingCollection<string> responses = new BlockingCollection<string>();

    void Start()
    {
        if (manager == null)
            manager = FindFirstObjectByType<EnvManager>();
        if (manager == null)
            Debug.LogWarning("[EnvServer] EnvManager를 찾을 수 없습니다. 씬에 EnvManager를 붙였는지 확인하세요.");

        running = true;
        thread = new Thread(ServerLoop) { IsBackground = true };
        thread.Start();
        Debug.Log($"[EnvServer] 127.0.0.1:{port} 에서 Python 연결을 기다리는 중");
    }

    // ---------------- 통신 스레드 ----------------
    void ServerLoop()
    {
        listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();

        while (running)
        {
            try
            {
                using (var client = listener.AcceptTcpClient())
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, new UTF8Encoding(false)))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    Debug.Log("[EnvServer] Python 연결됨");
                    string line;
                    while (running && (line = reader.ReadLine()) != null)
                    {
                        requests.Enqueue(line);            // 메인 스레드에 처리 요청
                        string reply = responses.Take();   // 처리 결과가 올 때까지 대기
                        writer.WriteLine(reply);           // Python으로 응답
                    }
                    Debug.Log("[EnvServer] Python 연결 종료");
                }
            }
            catch (Exception e)
            {
                if (running) Debug.LogWarning($"[EnvServer] {e.Message}");
            }
        }
    }

    // ---------------- 메인 스레드 ----------------
    void Update()
    {
        while (requests.TryDequeue(out var line))
        {
            string reply;
            try
            {
                reply = Handle(line);
            }
            catch (Exception e)
            {
                // 처리 중 에러가 나도 Python이 멈추지 않도록 반드시 응답을 보냄
                Debug.LogError($"[EnvServer] 처리 중 에러: {e}");
                reply = Fail("internal_error", e.Message);
            }
            responses.Add(reply);
        }
    }

    /// <summary>받은 메시지를 종류(type)별로 처리</summary>
    string Handle(string line)
    {
        JObject msg;
        try { msg = JObject.Parse(line); }
        catch { return Fail("invalid_json", "JSON 형식이 아닙니다"); }

        string type = (string)msg["type"];

        if (type == "ping")
            return ToLine(new JObject { ["type"] = "pong", ["message"] = "Unity 연결 성공" });

        if (manager == null)
            return Fail("internal_error", "EnvManager가 없습니다");

        switch (type)
        {
            case "reset":    return ToLine(manager.HandleReset(msg["task"] as JObject));
            case "step":     return ToLine(manager.HandleStep(msg));
            case "validate": return ToLine(manager.HandleValidate(msg));
            case "debug":    return ToLine(manager.DebugObjects());
            default:         return Fail("invalid_message", $"알 수 없는 메시지 종류: {type}");
        }
    }

    // ---------------- 도우미 ----------------
    static string ToLine(JObject obj) => obj.ToString(Formatting.None);   // 반드시 한 줄로

    static string Fail(string reason, string message) => ToLine(new JObject
    {
        ["success"] = false,
        ["fail_reason"] = reason,
        ["message"] = message
    });

    void OnDisable() => Stop();
    void OnApplicationQuit() => Stop();

    void Stop()
    {
        if (!running) return;
        running = false;
        listener?.Stop();
        responses.Add("{}");   // 대기 중인 통신 스레드를 깨워서 종료
    }
}
