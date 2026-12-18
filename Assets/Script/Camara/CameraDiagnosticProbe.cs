using System.IO;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;

/// <summary>
/// 相机诊断采样器（3C 调参用）——【纯诊断，不修改任何相机行为】。
///
/// 用途：把"玩家/敌人在屏幕上的位置、相机距离、两人间距、玩家速度"按帧落盘，
/// 用来和参考作品（艾尔登法环 / 终末地）同场景截图做对照，反推它们真正用的
/// 注视点权重、相机距离曲线、侧移偏移量——不用靠猜。
///
/// 使用：
///   1. 把本组件挂到场景里任意**常驻且启用**的物体上（推荐 `Player Camara`，它就是相机宿主）。
///      它不会自己创建宿主，必须手动挂。
///   2. Play 后按一次【F8】开始记录；再按【F8】停止。
///   3. 按【F9】记录一个"关键时刻"——同时存一张 PNG 截图到 Temp/CameraProbe/。
///   4. 退出 Play 后读 Temp/CameraProbe/probe_<时间戳>.csv。
///
/// CSV 列含义见列头注释；主相机投影用 ndcX/ndcY（-1..1，0=屏幕中心）。
/// 本脚本不写任何相机字段、不改 Cinemachine，删除它不会留下副作用。
///
/// 【实机（打包后）】整个组件自动失效：不监听 F8/F9、不建目录、不画左上角 HUD。
/// 屏幕 HUD 也只在「正在记录」时显示，空闲时不留任何常驻调试文字。
/// </summary>
public class CameraDiagnosticProbe : MonoBehaviour
{
    [Header("采样")]
    [Tooltip("采样频率（Hz）。30 足够分析，太高会让 CSV 很大；专项调试可临时 60")]
    [FormerlySerializedAs("sampleHz")] // 保留场景里已序列化的 30，改名不丢值
    [SerializeField] private float sampleRateHz = 30f;

    [Tooltip("输出目录（相对项目根）")]
    [SerializeField] private string outputDir = "Temp/CameraProbe";

    [Header("按键")]
    [Tooltip("开始/停止记录的按键")]
    [SerializeField] private Key toggleKey = Key.F8;

    [Tooltip("记录关键时刻 + 截图的按键")]
    [SerializeField] private Key snapshotKey = Key.F9;

    [Header("调试")]
    [Tooltip("在 Game 视图左上角显示记录状态与最新采样值（仅编辑器、且只在记录中显示；打包后永不显示）")]
    [SerializeField] private bool showOnScreenHud = true;

    [Header("参考目标（未锁定时用）")]
    [Tooltip("未锁定敌人时，改用它当目标继续计算 transverseDist / ndcTargetX / ndcTargetY。\n" +
             "不设的话自由段（state=free）这些列会全是 -1 / 0，A~E 段就没法分析横向间距。\n" +
             "3C 测试模式进入时会自动把 BOSS 推到这里；本字段只是给独立使用时的兜底。\n" +
             "S3 起取景口径与锁定一致：走 TargetingSystem.GetLockPointWorldPosition（根 + 1.6m），不再用根位置")]
    [SerializeField] private Transform referenceTarget;

    [Tooltip("参考目标写进 targetName 列的名字。看到「…(ref)」就说明这行用的是参考目标而不是真实锁定")]
    [SerializeField] private string referenceTargetName = "Boss(ref)";

    private bool recording;
    private float nextSampleTime;
    private string csvPath;
    private int sampleCount;
    private int snapshotCount;

    private Transform player;
    private TargetingSystem targeting;
    private Camera mainCam;

    // S1 追加列用：取景模式与手动让位状态（懒查找，运行时才存在 CameraBrain 时也能拿到）
    private PlayerCameraReset camReset;
    private CameraBrain brain;

    private string lastLine = "";
    private float startTime;

    // ---- 只读状态：供 3C 测试模式（Debug3CTestMode）的 HUD 显示记录状态 ----
    // 纯只读访问器，不改变本组件的任何行为；未开启测试模式时无人读取。
    /// <summary>当前是否正在记录。</summary>
    public bool IsRecording => recording;
    /// <summary>本次已写入的采样条数。</summary>
    public int SampleCount => sampleCount;
    /// <summary>当前 CSV 路径（未记录时为空字符串）。</summary>
    public string CurrentCsvPath => csvPath;
    /// <summary>输出目录（相对项目根）。</summary>
    public string OutputDirectory => outputDir;
    /// <summary>当前参考目标（未锁定时使用的替代目标；未设置时为 null）。</summary>
    public Transform ReferenceTarget => referenceTarget;

    /// <summary>
    /// 设置「参考目标」：未锁定敌人时用它当目标，保证自由段的 transverseDist / ndcTargetX / ndcTargetY
    /// 是真实值而不是 -1 / 0。传 null 关闭。3C 测试模式（Debug3CTestMode）进入时会把 BOSS 推过来。
    /// </summary>
    public void SetReferenceTarget(Transform target, string displayName = null)
    {
        referenceTarget = target;
        if (!string.IsNullOrEmpty(displayName)) referenceTargetName = displayName;
    }

    private void Awake()
    {
        // 相机诊断是纯开发工具：打包后的实机整体失效（不监听 F8/F9、不建 CSV 目录、不画 HUD）。
        if (!Application.isEditor)
        {
            enabled = false;
            return;
        }
    }

    private void Start()
    {
        var playerGo = GameObject.FindGameObjectWithTag("Player");
        if (playerGo != null)
        {
            player = playerGo.transform;
            targeting = playerGo.GetComponent<TargetingSystem>();
        }

        if (player == null)
            Debug.LogWarning("[CamProbe] 找不到 Player Tag 的物体——速度/投影列会全为 0。检查玩家根是否挂了 Player 标签。");

        Directory.CreateDirectory(outputDir);
    }

    private void Update()
    {
        var kb = Keyboard.current;
        if (kb != null)
        {
            if (kb[toggleKey].wasPressedThisFrame) ToggleRecording();
            if (kb[snapshotKey].wasPressedThisFrame) Snapshot();
        }

        if (!recording) return;
        if (Time.unscaledTime < nextSampleTime) return;
        nextSampleTime = Time.unscaledTime + 1f / Mathf.Max(sampleRateHz, 1f);
        Sample(false);
    }

    private void ToggleRecording()
    {
        if (recording) StopRecording();
        else StartRecording();
    }

    /// <summary>开始记录（幂等）。F8 与外部脚本（3C 测试模式）共用这一条路径。</summary>
    public void StartRecording()
    {
        if (recording) return;

        if (mainCam == null) mainCam = Camera.main;
        if (player == null)
        {
            var playerGo = GameObject.FindGameObjectWithTag("Player");
            if (playerGo != null)
            {
                player = playerGo.transform;
                targeting = playerGo.GetComponent<TargetingSystem>();
            }
        }

        string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
        csvPath = Path.Combine(outputDir, $"probe_{stamp}.csv");
        File.WriteAllText(csvPath, CsvHeader + "\n");
        sampleCount = 0;
        startTime = Time.unscaledTime;
        hasPrevSample = false;
        playerVelocity = Vector3.zero;
        recording = true;
        Debug.Log($"[CamProbe] 开始记录 → {csvPath}");
    }

    /// <summary>停止记录（幂等）。</summary>
    public void StopRecording()
    {
        if (!recording) return;
        recording = false;
        Debug.Log($"[CamProbe] 停止记录：{sampleCount} 条 → {csvPath}");
    }

    /// <summary>记录一个关键时刻并截图（和参考作品对照时用：同一情境两边各按一次）。</summary>
    private void Snapshot(string tag = null)
    {
        if (mainCam == null) mainCam = Camera.main;
        string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
        string mid = string.IsNullOrEmpty(tag) ? "" : Sanitize(tag) + "_";
        string png = Path.Combine(outputDir, $"shot_{snapshotCount++:D3}_{mid}{stamp}.png");
        Directory.CreateDirectory(outputDir);
        ScreenCapture.CaptureScreenshot(Path.GetFullPath(png));
        Debug.Log($"[CamProbe] 截图 → {png}");

        if (recording) Sample(true);
    }

    /// <summary>
    /// 外部调用：立刻打一个关键帧——截图 + 一行 MARK 采样（未在记录时只截图）。
    /// tag 非空会写进截图文件名，便于把关键帧对回节点（如 shot_000_A1_20261011_122636_123.png）。
    /// 返回是否成功发起截图。3C 测试模式抵达节点后自动调用本方法，不再需要按 F9。
    /// </summary>
    public bool CaptureSnapshot(string tag = null)
    {
        if (!Application.isPlaying) return false;
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null) return false;
        Snapshot(tag);
        return true;
    }

    /// <summary>把节点 ID 之类的文本压成安全文件名片段。</summary>
    private static string Sanitize(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_');
        return sb.ToString();
    }

    private const string CsvHeader =
        "t,state,camX,camY,camZ,camYaw,playerX,playerY,playerZ," +
        "playerSpeed,lateralSpeed,ndcPlayerX,playerDist," +
        "targetName,ndcTargetX,ndcTargetY,targetDist," +
        "playerToTargetDist,transverseDist,screenSeparation," +
        "aimSideOffset,proxySpeed," +
        // ---- S1 行尾追加列（不改既有列顺序/含义）----
        "camMode,yawErrDeg,autoYawRateDeg,manualYawActive,pitchTarget,distTarget," +
        // ---- 2026-10-14 构图环诊断列（再往行尾追加，仍满足「从行尾倒数」的解析约定）----
        "biasDeg,biasIntg,refTargetNdc,pullActive,guardActive,compGainNdPerDeg,solveErrNdc";

    // CSV 解析口径（重要）：proxySpeed 列写的是 "(size:1920x1080,fov:45.0)"——**内含逗号**，
    // 且关键帧行还会多一个 ",MARK"。所以这一列之后的追加列不能用固定下标取，
    // 一律【从行尾倒数】：camMode = r[len-6]、yawErrDeg = r[len-5]、autoYawRateDeg = r[len-4]、
    // manualYawActive = r[len-3]、pitchTarget = r[len-2]、distTarget = r[len-1]。
    // 既有列 t…proxySpeed（0..21）仍可固定下标（S1 之前 proxySpeed 是最后一列，那个逗号当时无害）。

    private void Sample(bool mark)
    {
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || player == null) return;

        string state = targetStateName();

        // 玩家投影：取胸口（与 PlayerCameraReset 的遮挡判定同口径 1.4m）
        Vector3 chest = player.position + Vector3.up * 1.4f;
        Vector3 pScreen = mainCam.WorldToScreenPoint(chest);
        float pNdcX = ToNdcX(pScreen.x), pNdcY = ToNdcY(pScreen.y);
        bool playerOnScreen = pScreen.z > 0f;

        // 目标投影。优先真实锁定目标；自由段（未锁定）退回到「参考目标」（3C 测试模式会推 BOSS 进来）。
        // 这样 A~E 段的 transverseDist / ndcTargetX / ndcTargetY 不再是 -1 / 0 的空列；
        // 是不是参考目标由 targetName 列的 "…(ref)" 后缀标明，state 列仍如实写 free / lock。
        Vector3 targetPos = Vector3.zero;
        bool hasTarget = false;
        string targetName = "-";
        if (targeting != null && targeting.HasTarget && targeting.CurrentTarget != null)
        {
            hasTarget = true;
            targetPos = targeting.LockPoint != null ? targeting.LockPoint.position : targeting.CurrentTarget.position;
            targetName = targeting.CurrentTarget.name;
        }
        else if (referenceTarget != null)
        {
            hasTarget = true;
            // S3：参考目标（测试台推入的 BOSS）必须走 LockPoint 同口径（根 + 锁定高度 1.6m），
            // 不许再用 BOSS 根位置（脚底）——那会让自由段 ndcTargetY / screenSeparation 整体偏低。
            targetPos = targeting != null
                ? targeting.GetLockPointWorldPosition(referenceTarget)
                : referenceTarget.position;
            targetName = string.IsNullOrEmpty(referenceTargetName) ? referenceTarget.name : referenceTargetName;
        }
        Vector3 tScreen = hasTarget ? mainCam.WorldToScreenPoint(targetPos) : Vector3.zero;
        float tNdcX = hasTarget ? ToNdcX(tScreen.x) : 0f;
        float tNdcY = hasTarget ? ToNdcY(tScreen.y) : 0f;
        bool targetOnScreen = hasTarget && tScreen.z > 0f;

        // 相机基向量（水平）
        Vector3 camFwd = mainCam.transform.forward; camFwd.y = 0f; camFwd.Normalize();
        Vector3 camRight = mainCam.transform.right; camRight.y = 0f; camRight.Normalize();

        Vector3 toTarget = hasTarget ? targetPos - player.position : Vector3.zero;
        toTarget.y = 0f;

        // 玩家真实速度：必须用"上一次采样到现在"的真实间隔，不能用 Time.deltaTime——
        // 本组件是低频采样（默认 30Hz），deltaTime 只是最后渲染帧的长度，会算成数倍虚高。
        float dtSinceLast = Time.unscaledTime - lastSampleTime;
        if (hasPrevSample && dtSinceLast > 1e-4f)
        {
            playerVelocity = (player.position - lastPlayerPos) / dtSinceLast;
            playerVelocity.y = 0f;
        }
        else
        {
            playerVelocity = Vector3.zero;
        }
        float playerSpeed = playerVelocity.magnitude;
        float lateralSpeed = Vector3.Dot(playerVelocity, camRight);
        lastPlayerPos = player.position;
        lastSampleTime = Time.unscaledTime;
        hasPrevSample = true;

        float playerDist = playerOnScreen ? pScreen.z : -1f;
        float targetDist = targetOnScreen ? tScreen.z : -1f;
        float sep = hasTarget ? toTarget.magnitude : -1f;
        float transverse = hasTarget ? Vector3.Dot(toTarget, camRight) : -1f;
        float screenSep = (playerOnScreen && targetOnScreen)
            ? Mathf.Sqrt(Mathf.Pow(pNdcX - tNdcX, 2f) + Mathf.Pow(pNdcY - tNdcY, 2f))
            : -1f;

        if (proxyRef == null) proxyRef = FindObjectOfType<CameraFollowProxy>();
        float aimSide = proxyRef != null ? proxyRef.AimSideOffset : 0f;

        // ---- S1 行尾追加列取值 ----
        // camMode：相机为什么在转（CameraBrain 的模式机）。S2 起 yawErrDeg / autoYawRateDeg 有真值
        // （来自 PlayerCameraReset 的自动跟随）；S3 起 pitchTarget 有真值（自动 pitch 命令后的 m_YAxis 值，
        // 只在该帧真的由自动 pitch 驱动时才有，否则 -1）；distTarget 属 S5，仍写 -1 表示"未实现"。
        if (camReset == null) camReset = FindObjectOfType<PlayerCameraReset>();
        if (brain == null) brain = FindObjectOfType<CameraBrain>();
        string camMode = brain != null ? brain.CurrentMode.ToString() : "-";
        int manualYawActive = (camReset != null && camReset.ManualYawActive) ? 1 : 0;
        // S5：本帧期望距离（写进 FreeLook MiddleRig 的轨道半径）。未收到距离命令时保持 −1 语义
        float distTarget = brain != null ? brain.DistanceTarget : -1f;

        string line = string.Join(",",
            (Time.unscaledTime - startTime).ToString("F3"),
            state,
            mainCam.transform.position.x.ToString("F3"),
            mainCam.transform.position.y.ToString("F3"),
            mainCam.transform.position.z.ToString("F3"),
            mainCam.transform.eulerAngles.y.ToString("F1"),
            player.position.x.ToString("F3"),
            player.position.y.ToString("F3"),
            player.position.z.ToString("F3"),
            playerSpeed.ToString("F3"),
            lateralSpeed.ToString("F3"),
            pNdcX.ToString("F4"),
            playerDist.ToString("F3"),
            targetName,
            tNdcX.ToString("F4"),
            tNdcY.ToString("F4"),
            targetDist.ToString("F3"),
            sep.ToString("F3"),
            transverse.ToString("F3"),
            screenSep.ToString("F4"),
            aimSide.ToString("F4"),
            "(size:" + Screen.width + "x" + Screen.height + ",fov:" + mainCam.fieldOfView.ToString("F1") + ")" + (mark ? ",MARK" : ""),
            camMode,
            // S2：自动跟随的输入误差（度，±180 环绕）与当帧实际生效的自动偏航角速度（度/秒）
            (camReset != null ? camReset.YawErrDeg : 0f).ToString("F1"),
            (camReset != null ? camReset.AutoYawRateDeg : 0f).ToString("F1"),
            manualYawActive,
            // pitchTarget（S3）：自动 pitch 命令后的 m_YAxis 目标值（已被 pitchMin/pitchMax 夹过）；
            // 本帧不是自动 pitch 驱动（自由态 / Recover / Regain / 被压制 / 手动让位）时保持 -1 语义
            (brain != null && brain.PitchTarget >= 0f ? brain.PitchTarget.ToString("F3") : "-1"),
            // distTarget（S5）：本帧期望距离（米）= 写进 FreeLook MiddleRig 的轨道半径。
            // 只可能 ≤ lockDistance；与既有列 playerDist（实测深度）相减 = 几何挤压量。
            // 未收到距离命令（策略没跑过）时保持 −1 语义
            distTarget >= 0f ? distTarget.ToString("F3") : "-1",
            // ---- 2026-10-14 构图环诊断（行尾追加，纯只读）----
            // 锁定构图外环（镜像）：偏置 / 积分 / 整形后参考值；回拉与「出框让位」两个布尔。
            camReset != null ? camReset.CompositionBiasDeg.ToString("F2") : "-999",
            camReset != null ? camReset.CompositionBiasIntegralDeg.ToString("F2") : "-999",
            camReset != null ? camReset.CompositionRefTargetNdc.ToString("F3") : "-999",
            (camReset != null && camReset.IsPullActive) ? "1" : "0",
            (camReset != null && camReset.IsCompositionGuardActive) ? "1" : "0",
            camReset != null ? camReset.CompositionGainNdcPerDeg.ToString("F5") : "-999",
            camReset != null ? camReset.CompositionSolveErrNdc.ToString("F4") : "-999");

        File.AppendAllText(csvPath, line + "\n");
        sampleCount++;
        lastLine = line;
    }

    private Vector3 lastPlayerPos;
    private Vector3 playerVelocity;
    private float lastSampleTime;
    private bool hasPrevSample;
    private CameraFollowProxy proxyRef;

    private string targetStateName()
    {
        if (targeting == null || !targeting.HasTarget) return "free";
        return "lock";
    }

    private static float ToNdcX(float px) => (px / Screen.width) * 2f - 1f;
    private static float ToNdcY(float py) => (py / Screen.height) * 2f - 1f;

    private void OnGUI()
    {
        // ① 打包后的实机绝不绘制调试 HUD —— 保证游戏画面无调试文字。
        if (!Application.isEditor) return;
        if (!Application.isPlaying) return;
        // ② 只在「正在记录」时绘制：空闲时左上角不再常驻「○ 待记录（F8 开始 / F9 截图）」。
        if (!showOnScreenHud || !recording) return;

        var style = new GUIStyle(GUI.skin.label) { fontSize = 13 };
        GUI.color = new Color(1f, 0.45f, 0.35f);
        GUI.Label(new Rect(12, 10, Screen.width - 24, 20),
            $"● REC  {sampleCount} 条  {csvPath}", style);
        GUI.color = Color.white;
        if (lastLine.Length > 0)
        {
            GUI.Label(new Rect(12, 30, Screen.width - 24, 20), lastLine, style);
            GUI.Label(new Rect(12, 50, Screen.width - 24, 20),
                $"相机FOV {Camera.main?.fieldOfView:F1}  |  分辨率 {Screen.width}x{Screen.height}", style);
        }
    }
}
