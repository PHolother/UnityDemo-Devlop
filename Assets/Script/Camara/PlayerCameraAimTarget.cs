using UnityEngine;

/// <summary>
/// 相机瞄准点（LookAt 目标）— 3C 重构「位置与瞄准解耦」的瞄准侧载体。
///
/// 挂载位置：作为 Player 的子物体，由 PlayerCameraFollow 自动创建/驱逐对齐。
/// 之所以用独立子物体而不是直接让 LookAt 指玩家：CinemachineFreeLook 的 Follow 与 LookAt
/// 必须是两个能表达不同位置的目标；把侧向偏移施加在 LookAt 上，才能做到
/// 「相机本体（Follow/Proxy）钉在玩家身上不横移，只转注视点」——即终末地/魂系的肩后观感。
///
/// 位置 = (玩家 XZ, Proxy 平滑 Y) + (0, aimHeight, 0) + CameraFollowProxy.AimOffsetWorld
/// 偏移方向随相机朝向（AimOffsetWorld = cameraRight × aimSideOffset），
/// 因此相机转动时偏移方向随动，不会出现"偏移方向突变 = Proxy 跳变"。
///
/// 高度基线为什么吃 Proxy 的平滑 Y 而不是玩家原始 Y：
///   CameraFollowProxy.SmoothProxyY 专门吸收 root motion 的下蹲/起身（闪避·冲刺）Y 突变。
///   若注视点直接读 playerTransform.position.y，那部分抖动会绕开该平滑，从俯仰方向漏回镜头。
///
/// 时序：[DefaultExecutionOrder(-10000)] 生效。本组件 LateUpdate 早于 CinemachineBrain
///   （Brain 为默认顺序 0 的 LateUpdate，见 CinemachineBrain.cs），因此同帧 Update 里
///   Proxy 算出的偏移与相机基向量都能被本帧的 Brain 消费。
/// </summary>
[DefaultExecutionOrder(-10000)]
public class PlayerCameraAimTarget : MonoBehaviour
{
    [Header("引用")]
    [Tooltip("玩家根 Transform（留空则自动按 Player Tag 查找）")]
    [SerializeField] private Transform playerTransform;

    [Tooltip("速度→偏移的提供者（CameraFollowProxy）。留空则自动从场景里找（首个激活实例）")]
    [SerializeField] private CameraFollowProxy followProxy;

    [Header("瞄准高度")]
    [Tooltip("注视点世界高度（米，相对 Proxy 平滑 Y）。原实现 = Composer.TrackedObjectOffset.y=1.8，重构后改由本瞄准点的实际高度承担（Composer offset 归零），避免两处写同一字段。默认保持 1.8 以不改变注视高度观感，可按手感下调（1.5 更偏肩部）")]
    [SerializeField] private float aimHeight = 1.8f;

    [Header("跟随限速（2026-10-12）")]
    [Tooltip("注视点水平跟随的最大速度（米/秒）：与 CameraFollowProxy.maxFollowSpeed 同源。\n" +
             "攻击/冲刺 root motion 会让玩家单帧位移冲到 0.14~0.33m（正常冲刺 0.02m），而注视点原先是\n" +
             "【直接吃玩家原始 XZ】（只有 Y 走 Proxy 平滑）⇒ 那一下位移会 1:1 变成视线旋转 = 用户报的「冲刺空挥时轻微晃动」。\n" +
             "8 与 Proxy 同值：正常跑 3 / 冲刺 6 完全不受影响，只削瞬跳。")]
    [SerializeField] private float maxFollowSpeed = 30f;

    [Header("跟随链安全绳（2026-10-17）")]
    [Tooltip("跟随链安全绳（米，水平距离）：Proxy（轨道中心）或注视点与玩家的距离超过它，就判定跟随链掉了" +
             "（Proxy Update 被卡住 / 注视点被卡住 / 瞬移没同步 / 演出交还失败），立刻把两者吸附回玩家。\n" +
             "为什么需要：症状「破防（或任何演出）之后视角完全不动、玩家自己跑出画面」＝ 跟随链停留在旧位置，\n" +
             "结构上只可能是 Proxy/注视点与玩家脱开；这条绳子让它不可能再脱开。\n" +
             "正常值：Proxy ≤ maxClampDist(0.8m)、注视点 ≤ 侧向偏移(0.6m)+震屏(0.75m)=1.35m ⇒ 2.0 不会误触发。\n" +
             "【在哪里配置】Player/CameraAimTarget 上的 PlayerCameraAimTarget（代码默认值只对新建实例有效）")]
    [SerializeField] private float followLeashDistance = 2f;

    [Header("调试")]
    [Tooltip("每帧打印瞄准点位置 / 侧向偏移 / 玩家速度（排查用，正式运行关）")]
    [SerializeField] private bool debugLog = false;

    /// <summary>当前瞄准点的目标世界位置（供重置/诊断读取）。</summary>
    public Vector3 AimPosition { get; private set; }

    // 命中震屏的注入偏移（相机局部：右/上）。由 CameraShakeController 写入。
    // 重构后震屏【只走这一条路径】，Composer 恒为基准值——原因见 CameraShakeController 注释。
    private Vector2 shakeLocal;
    private Camera cachedMainCam;

    /// <summary>命中震屏偏移（相机局部：x=右, y=上）。CameraShakeController 每帧写入。</summary>
    public Vector2 ShakeLocalOffset
    {
        get => shakeLocal;
        set => shakeLocal = value;
    }

    private void Start()
    {
        if (playerTransform == null)
        {
            var player = GameObject.FindGameObjectWithTag("Player");
            if (player != null) playerTransform = player.transform;
        }

        if (followProxy == null)
            followProxy = FindObjectOfType<CameraFollowProxy>();

        if (playerTransform == null)
        {
            // 不 disable：LateUpdate 里的惰性解析是玩家晚于本组件被实例化（换场景/重生）时的兜底，
            // disable 掉就永远救不回来了。这里只报警，让下一帧继续尝试。
            Debug.LogError("[PlayerCameraAimTarget] 首帧找不到玩家（Player Tag）；将继续按帧重试。");
            return;
        }

        // 首帧先对齐，避免从默认位置(0,0,0)向玩家平滑漂移的启动瞬态
        SnapToPlayer();
    }

    private void LateUpdate()
    {
        // 惰性解析：Start 的执行顺序不受我们控制（PlayerCameraFollow 会创建并注入引用），
        // 这里兜底一次，避免首帧拿不到引用而产生偏移空窗。
        if (playerTransform == null)
        {
            var player = GameObject.FindGameObjectWithTag("Player");
            if (player != null) playerTransform = player.transform;
        }
        if (followProxy == null)
            followProxy = FindObjectOfType<CameraFollowProxy>();
        if (playerTransform == null) return;

        Vector3 offset = followProxy != null ? followProxy.AimOffsetWorld : Vector3.zero;
        offset += ShakeWorldOffset();

        AimPosition = BasePosition() + offset;

        // ★ 2026-10-12 水平限速：注视点原本直接钉到"玩家原始 XZ + 偏移"，攻击 root motion 的单帧瞬跳
        //   会让视线被拽一下。与 Proxy 同一套限速语义（只限水平，Y 仍由 Proxy 平滑值承担）。
        {
            Vector3 cur = transform.position;
            Vector3 stepVec = new Vector3(AimPosition.x - cur.x, 0f, AimPosition.z - cur.z);
            // 自适应上限：与 CameraFollowProxy 同一口径（闪避那种"平滑持续高速"跟上；攻击那种"单帧瞬跳"削掉）。
            // 旧写法"闪避期间不限速"会让攻击瞬跳 1:1 变成视线旋转 = 用户报的"闪避+空挥时相机轻微晃动"。
            float baseCap = Mathf.Max(0.001f, maxFollowSpeed);
            bool attackLocked = followProxy != null && (followProxy.IsPlayerAttacking
                || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen));
            // 攻击/卡肉期间与 Proxy 同口径压低（否则注视点仍以 8m/s 跟着动画走，视线照样被拖）
            float cap = attackLocked && followProxy != null
                ? Mathf.Max(0.5f, followProxy.AttackFollowSpeed)
                : ((followProxy != null) ? Mathf.Max(baseCap, followProxy.PlayerPlanarSpeed * 1.2f) : baseCap);
            float maxStep = cap * Mathf.Max(Time.deltaTime, 1e-5f);
            if (stepVec.magnitude > maxStep)
                AimPosition = new Vector3(cur.x + stepVec.x / stepVec.magnitude * maxStep, AimPosition.y, cur.z + stepVec.z / stepVec.magnitude * maxStep);
        }
        transform.position = AimPosition;

        // ===== 跟随链安全绳（2026-10-17）=====
        // 症状（用户报）：「玩家自己的格挡被打穿后，视角完全不动、玩家跑出去」——即跟随链停在旧位置，
        // 玩家照常能跑、镜头不跟。可能来源：Proxy Update 被卡（早退/组件失活）、注视点被卡、
        // 瞬移没同步、演出（处决/大招）交还没收尾、时间缩放泄漏等。本组件每帧必跑，所以把绳子系在这里：
        // 只要 Proxy（轨道中心）或注视点与玩家的水平距离超过 followLeashDistance，就判定跟随链脱开，
        // 立刻把两者吸附回玩家 —— 结构上保证「玩家被留在画面外」不再发生。
        // 正常状态永不触发：Proxy 有 maxClampDist(0.8m) 全方向钳制，注视点只有侧向 0.6m + 震屏 0.75m。
        if (followLeashDistance > 0f)
        {
            Vector3 pFlat = new Vector3(playerTransform.position.x, 0f, playerTransform.position.z);

            if (followProxy != null)
            {
                Vector3 proxyFlat = new Vector3(followProxy.transform.position.x, 0f, followProxy.transform.position.z);
                float proxyOff = Vector3.Distance(proxyFlat, pFlat);
                if (proxyOff > followLeashDistance)
                {
                    followProxy.SnapToPlayer();
                    LogFollowLeash("轨道中心", proxyOff);
                }
            }

            Vector3 aimFlat = new Vector3(AimPosition.x, 0f, AimPosition.z);
            float aimOff = Vector3.Distance(aimFlat, pFlat);
            if (aimOff > followLeashDistance)
            {
                // Y 保持本帧算出的高度（Proxy 平滑 Y + aimHeight），只把水平位置拉回玩家
                AimPosition = new Vector3(playerTransform.position.x, AimPosition.y, playerTransform.position.z);
                transform.position = AimPosition;
                LogFollowLeash("注视点", aimOff);
            }
        }

        if (debugLog)
            Debug.Log($"[AimTarget] pos={AimPosition:F3} sideOffset={(followProxy != null ? followProxy.AimSideOffset : 0f):F3} " +
                      $"playerSpeed={(followProxy != null ? followProxy.PlayerPlanarSpeed : 0f):F2}");
    }

    private float lastLeashLogTime = -999f;

    /// <summary>
    /// 安全绳触发日志（限频 1 次/秒，附现场量用于定位根因）：这是异常路径，正常游戏永不出现。
    /// 若日志出现，看 timeScale（时间缩放泄漏）/ Proxy active（组件失活）/ 两坐标（谁卡住了）即可分诊。
    /// </summary>
    private void LogFollowLeash(string what, float offset)
    {
        if (Time.unscaledTime - lastLeashLogTime < 1f) return;
        lastLeashLogTime = Time.unscaledTime;

        bool proxyActive = followProxy != null && followProxy.enabled && followProxy.gameObject.activeInHierarchy;
        string proxyPos = followProxy != null ? followProxy.transform.position.ToString("F2") : "null";
        Debug.LogWarning($"[AimTarget] 跟随链安全绳触发：{what}偏离玩家 {offset:F2}m > {followLeashDistance:F2}m → 已吸附回玩家"
            + $"｜Proxy active={proxyActive} player={playerTransform.position.ToString("F2")} proxy={proxyPos}"
            + $" timeScale={Time.timeScale:F2} mode=FREELOOK");
    }

    /// <summary>
    /// 瞄准基线：XZ 取【Proxy 的平滑跟随基准】（2026-10-13 改，原为玩家原始 XZ），Y 取 Proxy 的平滑 Y。
    /// 为什么必须同源：相机位置已经平滑了，若注视点还吃玩家原始位置，root motion / 闪避爆发会
    /// 让"相机看向哪"跟着原始位移跳 ⇒ 视线照样被拽（表现为画面转/晃）。两者共用同一平滑基准后，
    /// 整条链路只有一处低通，玩家仍稳定在画面中心（+ aimSideOffset 的取景偏移）。
    /// </summary>
    private Vector3 BasePosition()
    {
        if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
        float baseY = followProxy != null ? followProxy.SmoothedY : playerTransform.position.y;
        if (followProxy != null)
        {
            Vector3 b = followProxy.SmoothedBaseXZ;
            return new Vector3(b.x, baseY + aimHeight, b.z);
        }
        return new Vector3(playerTransform.position.x, baseY + aimHeight, playerTransform.position.z);
    }

    /// <summary>
    /// 把相机局部的震屏偏移转成世界向量。用主相机的 right/up 作为基：
    /// 相机局部右/上在世界里就是"画面右/上"，因此震屏方向与观感一致。
    /// </summary>
    private Vector3 ShakeWorldOffset()
    {
        if (shakeLocal == Vector2.zero) return Vector3.zero;
        // 缓存 Camera.main（内部按 MainCamera tag 查找，逐帧调用浪费）
        if (cachedMainCam == null) cachedMainCam = Camera.main;
        if (cachedMainCam == null) return new Vector3(shakeLocal.x, shakeLocal.y, 0f);
        return cachedMainCam.transform.right * shakeLocal.x + cachedMainCam.transform.up * shakeLocal.y;
    }

    /// <summary>
    /// 注入引用（PlayerCameraFollow 创建本组件后立即调用）。
    /// 用公开方法而不是序列化字段，是因为该物体在运行时创建、无法在 Inspector 里连线。
    /// </summary>
    public void Bind(Transform player, CameraFollowProxy proxy)
    {
        if (player != null) playerTransform = player;
        if (proxy != null) followProxy = proxy;
    }

    /// <summary>立即对齐到玩家（瞬移/重置换目标/大招交还时调用），清除滞后。</summary>
    public void SnapToPlayer()
    {
        if (playerTransform == null) return;
        shakeLocal = Vector2.zero;
        AimPosition = BasePosition();
        transform.position = AimPosition;
    }
}
