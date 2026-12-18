using System.Collections.Generic;
using System.IO;
using Cinemachine;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 破防镜头探针（只观测、不改任何游戏逻辑；<b>零场景改动</b>——运行时自建 + DontDestroyOnLoad）。
///
/// 目的：把「玩家破防后退时镜头不跟、人物贴近/跑出屏幕」变成可读的数字。
/// 触发一次破防（<see cref="PlayerGuardController.IsHardControlLocked"/> 上升沿）就写一份 CSV：
///   &lt;项目根&gt;/ProbeLogs/guardbreak_cam_probe_&lt;时间戳&gt;.csv
/// 上升沿前 0.6s 的环形缓冲也会一起写进去（看清破防前的机位），破防后继续记 3.5s。
///
/// 【判读表】（看 dCamPlayer / orbitRadius / squeezeActive 三列就够）
/// · dProxyPlayer ≈ 0、followRatio ≈ 1，但 dCamPlayer 一路掉到 &lt; 3m ⇒ 不是代理没跟，是【轨道半径】被压小：
///   orbitRadius 从 5.2 掉下来 + squeezeActive=1 ⇒ 几何挤压（墙/边界）；tooClose=1 ⇒ 目标过近；yAxis 变了 ⇒ 俯仰。
/// · stepProxy ≈ 0 而 stepPlayer &gt; 0、dProxyPlayer 涨到击退距离 ⇒ 代理门控掉线（isBroken 列会先变 0）。
/// · 全列正常（dCamPlayer ≈ orbitRadius + offset、playerHeightFrac ≈ 0.45）⇒ 不是跟随/距离问题，去查别的 vcam。
///
/// 【为什么相机↔玩家距离 = 轨道半径 + proxy 前后偏移】
///   proxy = 玩家 + camBack·offsetVec.y；相机 = proxy + camBack·radius ⇒ 距离 = radius + offset。
///   ⇒ offset 只能把相机「拽远」，不可能让玩家贴近镜头；「贴近/出画」只可能来自 radius 变小。
///
/// 配置位置＝本文件顶部的开关常量（探针由代码自建，Inspector 值不会被序列化保留）。
/// 想关掉：把 enabledFlag 改 false，或直接删掉这个脚本。
/// </summary>
public class GuardBreakCameraProbe : MonoBehaviour
{
    /// <summary>总开关（代码常量：探针物体是运行时自建的，Inspector 里改不会保留）。</summary>
    private const bool enabledFlag = true;
    /// <summary>破防上升沿之前保留多少秒的上下文。</summary>
    private const float preContextSeconds = 0.6f;
    /// <summary>破防之后继续记录多少秒。</summary>
    private const float recordSeconds = 3.5f;
    /// <summary>同一次破防最多记多少行（防卡住时无限增长）。</summary>
    private const int maxRows = 4000;
    /// <summary>一次 Play 最多写几份 CSV（防反复破防刷出一堆文件）。</summary>
    private const int maxWritesPerSession = 6;

    private PlayerGuardController guard;
    private PlayerHurtController hurt;
    private CameraFollowProxy proxy;
    private PlayerCameraReset reset;
    private CinemachineFreeLook freeLook;
    private CinemachineBrain brain;
    private Camera cam;
    private bool resolved;

    private readonly List<string> ring = new List<string>();
    private List<string> rows;
    private bool recording;
    private float recordEndTime;
    private bool wasLocked;
    private Vector3 lastPlayerPos;
    private Vector3 lastProxyPos;
    private float prevTime = -1f;
    private int writeCount;

    // 汇总（写文件时算）
    private float maxDProxyPlayer, minDcamPlayer, minOrbitRadius, maxHeightFrac, minDesired;
    private float maxStepPlayerWhenProxyStill;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    private static void AutoCreate()
    {
        if (!enabledFlag) return;
        if (Object.FindObjectOfType<GuardBreakCameraProbe>() != null) return;
        var go = new GameObject("[GuardBreakCameraProbe]");
        Object.DontDestroyOnLoad(go);
        go.AddComponent<GuardBreakCameraProbe>();
    }

    private void Update()
    {
        if (!enabledFlag) return;
        if (!Resolve()) return;

        var playerTr = guard.transform;
        Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
        Vector3 camFwd = cam != null ? cam.transform.forward : Vector3.forward;

        float dt = prevTime < 0f ? 0f : Time.time - prevTime;
        prevTime = Time.time;

        Vector3 playerPos = playerTr.position;
        Vector3 proxyPos = proxy.transform.position;
        Vector3 deltaP = playerPos - lastPlayerPos;
        Vector3 deltaX = proxyPos - lastProxyPos;
        float stepPlayer = new Vector2(deltaP.x, deltaP.z).magnitude;
        float stepProxy = new Vector2(deltaX.x, deltaX.z).magnitude;
        float dProxyPlayer = new Vector2(playerPos.x - proxyPos.x, playerPos.z - proxyPos.z).magnitude;

        // 相机↔玩家：水平距离 + 沿视轴深度（深度才对应"人物在画面里多大"）
        Vector3 chest = playerPos + Vector3.up * 1.0f;
        Vector3 toChest = chest - camPos;
        float camDepth = Mathf.Max(0.05f, Vector3.Dot(toChest, camFwd));
        float dCamPlayerH = new Vector2(playerPos.x - camPos.x, playerPos.z - camPos.z).magnitude;
        float fovV = cam != null ? cam.fieldOfView : 45f;
        float heightFrac = 1.8f / (2f * camDepth * Mathf.Tan(fovV * 0.5f * Mathf.Deg2Rad));

        float orbitRadius = -1f;
        float yAxis = -1f, xAxis = -1f, animNt = -1f;
        int animHash = 0;
        if (freeLook != null)
        {
            if (freeLook.m_Orbits != null && freeLook.m_Orbits.Length > 1) orbitRadius = freeLook.m_Orbits[1].m_Radius;
            yAxis = freeLook.m_YAxis.Value;
            xAxis = freeLook.m_XAxis.Value;
        }
        var anim = playerTr.GetComponent<Animator>();
        if (anim != null)
        {
            var st = anim.GetCurrentAnimatorStateInfo(0);
            animHash = st.shortNameHash;
            animNt = st.normalizedTime;
        }

        string line = string.Join(",",
            Time.frameCount.ToString(),
            Time.time.ToString("0.000"),
            dt.ToString("0.0000"),
            Time.timeScale.ToString("0.00"),
            (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) ? "1" : "0",
            guard.IsHardControlLocked ? "1" : "0",
            guard.IsGuardActive ? "1" : "0",
            (hurt != null && hurt.IsStunned) ? "1" : "0",
            animHash.ToString(),
            animNt.ToString("0.000"),
            playerPos.x.ToString("0.000"), playerPos.z.ToString("0.000"),
            proxyPos.x.ToString("0.000"), proxyPos.z.ToString("0.000"),
            stepPlayer.ToString("0.0000"), stepProxy.ToString("0.0000"),
            dProxyPlayer.ToString("0.000"),
            camPos.x.ToString("0.000"), camPos.y.ToString("0.000"), camPos.z.ToString("0.000"),
            dCamPlayerH.ToString("0.000"), camDepth.ToString("0.000"),
            orbitRadius.ToString("0.000"), yAxis.ToString("0.000"), xAxis.ToString("0.00"),
            (reset != null ? reset.DesiredDistance.ToString("0.000") : "-1"),
            (reset != null && reset.SqueezeActive) ? "1" : "0",
            (reset != null ? reset.LastSqueezeDistance.ToString("0.000") : "-1"),
            (reset != null && reset.TargetTooCloseEngaged) ? "1" : "0",
            (reset != null ? reset.NdcPlayerX.ToString("0.000") : "-1"),
            heightFrac.ToString("0.000"));

        lastPlayerPos = playerPos;
        lastProxyPos = proxyPos;

        ring.Add(line);
        while (ring.Count > 240) ring.RemoveAt(0); // ~0.6s @ 最坏 400fps 也够

        bool locked = guard.IsHardControlLocked;
        if (locked && !wasLocked && writeCount < maxWritesPerSession)
        {
            recording = true;
            recordEndTime = Time.time + recordSeconds;
            rows = new List<string>();
            rows.AddRange(ring);      // 带上破防前的上下文
            ResetStats();
        }
        else if (recording)
        {
            rows.Add(line);
            TrackStats(stepPlayer, stepProxy, dProxyPlayer, dCamPlayerH, orbitRadius, heightFrac);
            if (Time.time >= recordEndTime || rows.Count >= maxRows)
            {
                Flush();
                recording = false;
            }
        }
        wasLocked = locked;
    }

    private void ResetStats()
    {
        maxDProxyPlayer = 0f; minDcamPlayer = 999f; minOrbitRadius = 999f;
        maxHeightFrac = 0f; minDesired = 999f; maxStepPlayerWhenProxyStill = 0f;
    }

    private void TrackStats(float stepPlayer, float stepProxy, float dProxyPlayer,
                            float dCamPlayerH, float orbitRadius, float heightFrac)
    {
        if (dProxyPlayer > maxDProxyPlayer) maxDProxyPlayer = dProxyPlayer;
        if (dCamPlayerH < minDcamPlayer) minDcamPlayer = dCamPlayerH;
        if (orbitRadius > 0f && orbitRadius < minOrbitRadius) minOrbitRadius = orbitRadius;
        if (heightFrac > maxHeightFrac) maxHeightFrac = heightFrac;
        if (reset != null && reset.DesiredDistance > 0f && reset.DesiredDistance < minDesired) minDesired = reset.DesiredDistance;
        if (stepProxy < 0.001f && stepPlayer > 0.005f && stepPlayer > maxStepPlayerWhenProxyStill)
            maxStepPlayerWhenProxyStill = stepPlayer;
    }

    private void Flush()
    {
        try
        {
            string root = Directory.GetParent(Application.dataPath).FullName;
            string dir = Path.Combine(root, "ProbeLogs");
            Directory.CreateDirectory(dir);
            string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string path = Path.Combine(dir, "guardbreak_cam_probe_" + stamp + ".csv");

            var sb = new System.Text.StringBuilder(64 * 1024);
            sb.AppendLine("# 破防镜头探针 v1 · 相机↔玩家水平距离 = 轨道半径 + proxy 前后偏移；「贴近/出画」只可能来自半径变小");
            sb.AppendLine("# 判读：dCamPlayH 掉到 <3 且 orbitRadius 变小 ⇒ 引擎推近；squeeze=1 几何挤压 / tooClose=1 目标过近 / yAxis 变 ⇒ 俯仰");
            sb.AppendLine("frame,t,dt,timeScale,hitstop,guardLock,isGuarding,isStunned,animHash,animNt," +
                          "playerX,playerZ,proxyX,proxyZ,stepPlayer,stepProxy,dProxyPlayer," +
                          "camX,camY,camZ,dCamPlayH,camDepth,orbitRadius,yAxis,xAxis,desiredDist,squeeze,lastSqueeze,tooClose,ndcPlayerX,heightFrac");
            for (int i = 0; i < rows.Count; i++) sb.AppendLine(rows[i]);
            sb.AppendLine("# SUMMARY rows=" + rows.Count
                + " maxDProxyPlayer=" + maxDProxyPlayer.ToString("0.000")
                + " minDcamPlayerH=" + minDcamPlayer.ToString("0.000")
                + " minOrbitRadius=" + minOrbitRadius.ToString("0.000")
                + " minDesiredDist=" + minDesired.ToString("0.000")
                + " maxPlayerHeightFrac=" + maxHeightFrac.ToString("0.000")
                + " maxStepPlayerWhileProxyStill=" + maxStepPlayerWhenProxyStill.ToString("0.000"));
            File.WriteAllText(path, sb.ToString());
            writeCount++;
            Debug.Log("[GuardBreakCamProbe] 已写 " + path + "（第 " + writeCount + " 次）"
                + " minOrbitRadius=" + minOrbitRadius.ToString("0.00")
                + " minDcamPlayerH=" + minDcamPlayer.ToString("0.00")
                + " maxDProxyPlayer=" + maxDProxyPlayer.ToString("0.00"));
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[GuardBreakCamProbe] 写文件失败：" + e.Message);
        }
        rows = null;
    }

    private bool Resolve()
    {
        if (resolved && guard != null && proxy != null) return true;
        guard = FindObjectOfType<PlayerGuardController>();
        if (guard == null) return false;
        hurt = guard.GetComponent<PlayerHurtController>();
        proxy = FindObjectOfType<CameraFollowProxy>();
        reset = FindObjectOfType<PlayerCameraReset>();
        freeLook = FindObjectOfType<CinemachineFreeLook>();

        // 相机要取「真正在渲染的那一台」：场景里有两台 Camera，Cinemachine 只驱动挂了 Brain 的那台
        cam = null;
        if (brain == null || !brain.isActiveAndEnabled)
        {
            brain = null;
            foreach (var b in FindObjectsOfType<CinemachineBrain>())
            {
                var c = b.GetComponent<Camera>();
                if (c != null && c.isActiveAndEnabled && b.isActiveAndEnabled) { brain = b; cam = c; break; }
            }
        }
        if (cam == null && brain != null) cam = brain.GetComponent<Camera>();
        if (cam == null || !cam.isActiveAndEnabled) cam = Camera.main;

        resolved = guard != null && proxy != null;
        if (resolved)
        {
            lastPlayerPos = guard.transform.position;
            lastProxyPos = proxy.transform.position;
        }
        return resolved;
    }
}
