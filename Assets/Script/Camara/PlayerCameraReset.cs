using Cinemachine;
using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerCameraReset : MonoBehaviour
{
    private CinemachineFreeLook freeLook;
    private Transform playerTransform;
    private TargetingSystem targetingSystem;
    private Camera mainCam;

    private bool isResetting;
    private float resetTimer;
    private float startX, startY, targetX;

    [SerializeField] private float targetY = 0.5f;
    [SerializeField] private float resetSpeed = 8f;
    [SerializeField] private InputActionReference lookAction;

    [Header("鼠标输入")]
    [Tooltip("鼠标视角低通滤波系数（越大越跟手，越小越平滑。原始 delta 高频噪声会变成视角抖动）")]
    [SerializeField] private float lookSmooth = 20f;
    [Tooltip("判定玩家正在转视角的输入阈值（用平滑后的值判定，免疫原始噪声）")]
    [SerializeField] private float turnThreshold = 999f;

    [Header("锁定取景（S2：yaw = 鼠标输入 + 自动跟随）")]
    [Tooltip("诊断开关：完全禁用锁定取景修正（排查抖动源用）")]
    [SerializeField] private bool enableFraming = true;
    [Tooltip("3C 测试模式（Debug3CTestMode）压制锁定取景修正时置 true。\n" +
             "只停用三套取景接管（ApplyFraming / 出屏回拉 / 玩家被遮挡回正），" +
             "中键重置与锁定时的 Y 轴钳制仍然生效——所以不要用 enableFraming 代替它")]
    [SerializeField] private bool suppressFraming = false;
    [Tooltip("攻击/卡肉期 yaw 自动跟随速率阻尼倍数（0~1）：攻击期 maxAutoYawRate 压到 ×该值（低速平滑跟踪），解除后按 attackYawResumeTau 缓升回全速")]
    [SerializeField] private float attackYawRateScale = 0.15f;

    [Tooltip("攻击 yaw 速率缓变时间常数（秒）：进出攻击共用的一阶缓变（attackYawRateScale ↔ 1 之间），与 followTauRampTau 同哲学")]
    [SerializeField] private float attackYawResumeTau = 0.6f;

    [Tooltip("【贴身追踪】锁定目标水平距离 ≤ 此值时，攻击期【完全不阻尼】自动偏航 ⇒ 相机全速跟住贴身环绕的 BOSS。\n" +
             "为什么需要：攻击阻尼是 2026-10-13 为「空挥相机晃动」加的，0.15 把偏航压到 30°/s；\n" +
             "而 BOSS 贴身（半径约 2m）环绕慢走时目标方位角速度可达 60~90°/s ⇒ 相机必然跟不上，\n" +
             "BOSS 被甩离屏幕中心（确定性装置实测 2m/60° 环绕 + 玩家持续攻击：BOSS 屏 X 均值 0.51、P90 0.67、\n" +
             "最大 0.92 —— 几乎出框；同一装置不攻击时只有 0.09/0.08）。\n" +
             "空挥场景发生在常规交战距离（≈lockDistance 5.2m）⇒ 只要本值 < 那个距离，空挥行为逐字不变。\n" +
             "【在哪里配置】Player Camara 上的 PlayerCameraReset；改完 Ctrl+S 存场景")]
    [SerializeField] private float closeAssistNearDistance = 2.5f;

    [Tooltip("【贴身追踪】锁定目标水平距离 ≥ 此值时恢复原攻击阻尼（空挥行为不变）；两值之间按距离线性淡出。\n" +
             "默认 4.5 = 常规交战距离（5.2m）之外 ⇒ 只有在明显贴身时才放开速率。\n" +
             "调大 = 更早开始放开（更跟手，但更靠近常规距离时空挥阻尼变弱）。")]
    [SerializeField] private float closeAssistFarDistance = 4.5f;

    /// <summary>
    /// 3C 测试模式用：临时压制锁定取景修正（保留中键重置 / Y 轴钳制）。
    /// 运行时置位、退出 Play 自动还原；正常游戏流程不读取本属性。
    /// </summary>
    public bool SuppressFraming
    {
        get => suppressFraming;
        set => suppressFraming = value;
    }
    // 垂直取景修正已移除（m_YAxis 联动导致视角突然向下弹回，垂直交还玩家鼠标控制）
    // S2：屏幕投影 P 控制（screenSmooth / enableHardClamp / clampSpeed / targetBlendSpeed）已由
    // 「方位角自动跟随」取代，那几个字段一并删除——它们只在旧 P 控制里用过，留着是死参数。
    // 值为 0.75 的 clampWidth / clampHeight 保留：前者仍是出屏回拉的交还边界，两者都还画调试框。

    [Header("锁定范围矩形（S2：只剩 Regain 交还边界 + 调试框）")]
    [Tooltip("出屏回拉（Regain）交还给自动跟随的水平边界（相对半屏 NDC；实际判定用 clampWidth + 0.1）。\n" +
             "S1 之前它同时是投影 P 控制的钳制半宽，S2 起不再参与 Lock 取景")]
    [SerializeField] private float clampWidth = 0.25f;
    [Tooltip("调试框红框半高（相对半屏高），只影响 OnGUI")]
    [SerializeField] private float clampHeight = 0.25f;
    [Tooltip("锁定时 Y 轴（俯仰）下限：0=相机贴地，0.35=相机高度约 0.9m。防鼠标上滑把相机压到玩家脚下")]
    [SerializeField] private float yMinLocked = 0.35f;
    [Tooltip("锁定时 Y 轴（俯仰）上限：1=正上方（顶 rig radius=0，万向锁区），0.85=限制抬头最大角度防巨幅旋转")]
    [SerializeField] private float yMaxLocked = 0.85f;
    [Tooltip("手动转视角停手后，取景修正恢复前的延迟（秒），让手动输入消散")]
    [SerializeField] private float manualReleaseDelay = 0.3f;

    [Header("出屏回拉（方位角直达模式）")]
    [Tooltip("BOSS 投影越出屏幕边缘时，改用世界坐标方位角回拉（屏幕投影在背后半球无定义、且低通滞后会高增益振荡——突刺穿过 BOSS 时表现为高速转 2~3 圈才找回）")]
    [SerializeField] private bool enableOffscreenPull = true;
    [Tooltip("回拉最大角速度（度/秒）：180° 最坏角差约 1 秒内拉回")]
    [SerializeField] private float pullMaxSpeed = 300f;
    [Tooltip("回拉角加速度（度/秒²）：起转/收转的平滑斜坡，防瞬间角速度突变")]
    [SerializeField] private float pullAccel = 2000f;
    [Tooltip("角差→目标速度增益（1/秒）：末段按角差比例平滑减速收敛到视轴")]
    [SerializeField] private float pullGain = 6f;

    [Header("玩家被遮挡回正（锁定目标挡在玩家身前）")]
    [Tooltip("启用：锁定的目标比玩家更靠近相机、且投影压住玩家（看得见锁定图标、看不见玩家）时，视角快速回正")]
    [SerializeField] private bool enablePlayerFrontRecover = true;
    [Tooltip("深度容差（米）：目标投影深度比玩家近这么多才算挡在玩家身前（滤掉并排/擦肩瞬间的深度噪声）")]
    [SerializeField] private float playerFrontDepthBias = 0.25f;
    [Tooltip("投影重叠半径（相对半屏）：目标躯干锚点与玩家胸口投影距离小于此值才判定压住玩家（目标只在侧边没挡住时不回正）")]
    [SerializeField] private float playerOccludeScreenRadius = 0.35f;
    [Tooltip("玩家胸口高度（米）：取胸口做投影/深度比较，与目标锚点（躯干≈1.6m）口径尽量接近")]
    [SerializeField] private float playerChestHeight = 1.4f;
    [Tooltip("被遮挡回正速度（1/秒）：与原有回正 resetSpeed 同口径（8≈0.125s 转到位）——参考锁定丢失时的回正速度")]
    [SerializeField] private float playerFrontRecoverSpeed = 8f;

    [Header("调试框")]
    [Tooltip("显示锁定范围调试矩形（Game 视图中心：红=实际生效范围，绿=观察框）")]
    [SerializeField] private bool showDebugFrame = true;
    [Tooltip("调试矩形半宽（相对半屏宽，独立于 clampWidth，用于规划范围）")]
    [SerializeField] private float debugFrameWidth = 0.25f;
    [Tooltip("调试矩形半高（相对半屏高）")]
    [SerializeField] private float debugFrameHeight = 0.25f;

    private Vector2 smoothedLook; // 鼠标输入低通缓存（供取景修正判定转视角）

    // ---- S2 自动跟随状态 ----
    private float smoothedYawErr;      // 一阶低通后的方位角误差（度）。不归一化——按最短角差递推，跨 ±180° 不跳变
    private bool yawLagInitialized;    // 低通初值是否就绪（换目标 / 从 Recover·Regain 交还时重新起跳）
    private float lastYawErrDeg;       // 探针 yawErrDeg：本帧原始方位角误差（度，未滞后）
    private float lastAutoYawRateDeg;  // 探针 autoYawRateDeg：本帧实际生效的自动偏航角速度（度/秒；让位/死区内为 0）

    // ---- 2026-10-12 构图（问题 1）：BOSS 镜像到玩家另一侧 ----
    private float compositionBiasDeg;      // 最终方位角偏置（度）= 比例项 + 积分项：正 = BOSS 左移；要 BOSS 右移取负
    private float compositionBiasIntegral; // 积分项（慢速修正模型误差；比例项见 CameraBrain.compositionProportionalGain）
    private float lastCompErr;             // 上一帧构图误差符号（大误差换向时按比例缩小积分，去饱和用）
    private const float compositionReverseResetBand = 0.06f; // 去饱和触发阈值（NDC）：小于它视为稳态微抖，不动积分
    private CameraFollowProxy followProxy;   // 闪避判定用（懒解析）
    private float compositionTargetSmooth;  // 整形后的镜像目标（阶跃→斜坡，压制构图环过冲）
    private bool compositionRefInit;        // 整形器初值是否就绪
    private bool compositionReanchor = true; // 换目标 / 重新进入锁定：把参考锚在当帧 BOSS 屏 X（无扰切换）
    private bool compositionGuardActive;     // 「BOSS 出框让位」生效中（带滞回；退出后重新锚定接管）
    private Transform lastCompositionTarget; // 上一次做构图的锁定目标（换目标即重锚）
    private float lastCompositionGain;       // 探针/诊断：本帧实测灵敏度 g = d(BOSS 屏X)/d(yaw)（NDC/度）
    private float lastSolveErr;              // 探针/诊断：本帧解算误差（目标屏X − 实际屏X）
    /// <summary>灵敏度下限：|g| 低于此值视为几何退化（解算结果会爆），改让位。</summary>
    private const float compositionGainFloor = 0.0015f;
    private float lastNdcPlayerX;      // 探针/诊断：玩家胸口屏幕 X（NDC）
    private float lastNdcTargetX;      // 探针/诊断：锁定目标 LockPoint 屏幕 X（NDC）

    // ---- S3 自动 pitch 状态 ----
    private float lastPitchErrDeg;     // 探针/诊断：本帧「视线 → 目标」的竖直夹角（度，正 = 目标在视线上方）
    private bool pendingPitchFollow;   // 本帧是否由自动 pitch 驱动俯仰（只有 Lock/Acquire 分支置位）
    private float pendingPitchDelta;   // 本帧俯仰轴增量（由 CameraBrain 夹进 [pitchMin, pitchMax]）

    private bool manualOverride; // 玩家手动转视角 → 自动跟随暂停标志
    private float manualOverrideUntil; // 暂停解除时间（停手后延迟恢复）
    private PlayerCameraAimTarget aimTarget;
    private bool pulling;       // 出屏回拉模式激活中（接管 ApplyFraming）
    private float pullSpeed;    // 当前回拉角速度（度/秒，带符号）
    private bool playerFrontRecovering; // 玩家被遮挡回正进行中（接管 LateUpdate）
    private float playerFrontTimer;     // 回正进度（0→1，速度 = playerFrontRecoverSpeed）
    private float playerFrontStartX;    // 回正起始 m_XAxis
    private float playerFrontTargetX;   // 回正目标 m_XAxis（相机绕到玩家背后）

    // ---- S1 单一写入者重构：本组件只产出「意图」，由 CameraBrain 统一写 m_XAxis / m_YAxis ----
    private CameraBrain brain;
    private CameraBrain.CameraMode pendingMode;
    private CameraBrain.YawWrite pendingYawWrite;
    private float pendingYawValue;
    private bool pendingLockPitchClamp;

    [Header("模式（S2）")]
    [Tooltip("获得目标后的过渡时长（秒）：此期间模式标记为 Acquire，并把自动跟随增量按线性权重 0→1 淡入（占位 0.25）")]
    [SerializeField] private float acquireBlendTime = 0.25f;
    private float targetAcquiredTime = -999f;
    private Transform lastAcquiredTarget;

    // ==================================================================================
    //  S5：距离与几何挤压（母本 §四 S5，170–176 行）
    //
    //  口径（母本没定义的部分，见 S5验收报告.md §四「口径决策」）：
    //   · distTarget = 【本帧期望距离】= 写进 FreeLook MiddleRig 的 m_Radius（米）。
    //     探针既有列 playerDist 是**实测**相机↔玩家深度（含 rig 混合与几何挤压的最终结果）；
    //     两列相减就是几何挤压量。
    //   · 期望距离**只可能 ≤ lockDistance**：取景分支永不为了「敌人出框」拉远
    //     （C 弧要 +56% 已被实战数据否决，母本 §四 S5 第 1 条 / §八.4）。
    //   · 只有两条例外允许临时推近：① 几何挤压（墙体/地面）② 「目标过近」。
    //   · 平滑：**推近当帧生效、恢复走一阶低通**（进快出慢）⇒ 期望距离的时序是「单调下跳 +
    //     指数恢复」，结构上不可能振荡（母本 §五 验收要求「不振荡」）；两个触发源都有滞回，
    //     且判据只用**几何量**（不读本帧命令值）⇒ 没有反馈回路。
    // ==================================================================================

    [Header("距离与几何挤压（S5 占位值，勿调优）")]
    [Tooltip("期望距离（米）：相机 ↔ 玩家轨道半径。占位 5.2（母本 §五；S2/S3 实战实测 P50 = 5.14）。\n" +
             "本值会被写到 FreeLook MiddleRig 的 m_Radius（唯一写入者是 CameraBrain）。\n" +
             "S5 明确：不为了「敌人出框」拉远；只有「几何挤压」与「目标过近」两条例外允许临时推近。\n" +
             "【在哪里配置】Player Camara 上的 PlayerCameraReset；改完 Ctrl+S 存场景")]
    [SerializeField] private float lockDistance = 5.2f;

    [Header("画幅自适应（打包全屏 16:10 vs 编辑器 16:9）")]
    [Tooltip("开启：按当前屏幕宽高比自动换算垂直 FOV，保持水平视野与参考画幅一致。\n" +
             "为什么：编辑器 Game 视图按 1920×1080（16:9）调参；实机全屏 2560×1600（16:10）时若仍用 45° 垂直 FOV，" +
             "水平视野会窄约 10%，人物看起来更贴脸。开启后 16:10 的垂直 FOV 自动变约 50°，水平视野与编辑器一致。\n" +
             "【在哪里配置】Player Camara 上的 PlayerCameraReset")]
    [SerializeField] private bool adaptFovToAspect = true;

    [Tooltip("参考画幅宽高比：游戏调参所用画幅（1920×1080 = 1.7778）")]
    [SerializeField] private float referenceAspect = 16f / 9f;

    [Tooltip("参考画幅下的垂直 FOV（度）：Cinemachine 默认 45")]
    [SerializeField] private float referenceVerticalFov = 45f;

    [Tooltip("推近下限（米）：两条例外叠加后的期望距离不会低于此值（防止相机贴到玩家身上）")]
    [SerializeField] private float minDistance = 1.5f;

    [Tooltip("恢复时间常数（秒）：触发解除后期望距离按一阶低通回到 lockDistance。\n" +
             "推近是当帧生效的（相机不穿墙优先），恢复慢 ⇒ 「进快出慢」= 不振荡")]
    [SerializeField] private float distanceReleaseTau = 0.3f;

    [Header("几何挤压（S5：墙体 / 地面把相机推近）")]
    [Tooltip("启用几何挤压探测：从玩家胸口沿「当前相机方向」做球形投射，命中环境几何则临时推近。\n" +
             "⚠ 与 CinemachineCollider 的 m_AvoidObstacles 无关——场景里它是 0（地板误判导致冲刺振荡被禁用）")]
    [SerializeField] private bool enableGeometrySqueeze = true;

    [Tooltip("探测球半径（米）= 相机允许贴墙的余量：太小会穿墙，太大会一直被推近")]
    [SerializeField] private float squeezeProbeRadius = 0.25f;

    [Tooltip("命中后额外安全余量（米）：允许距离 = 命中距离 − 该值")]
    [SerializeField] private float squeezePadding = 0.3f;

    [Tooltip("法线 Y 大于该值的命中视为「地面/坡面」直接忽略。\n" +
             "★ 这是 S2 已定位的冲刺振荡根因（CinemachineCollider + 地板）的定点修复：\n" +
             "相机俯视 Proxy 时射线必然穿过地面平面，不排除就会把地板当墙推挤")]
    [SerializeField] private float squeezeFloorNormalY = 0.6f;

    [Tooltip("几何挤压的碰撞层（默认全层但排除 Ignore Raycast）。玩家与锁定目标由代码单独排除")]
    [SerializeField] private LayerMask squeezeCollideMask = ~(1 << 2);

    [Tooltip("命中后的追加余量（米）：允许距离再减该值，避免障碍边缘抖动时距离反复贴着命中点。\n" +
             "真正的「放开」由外层一阶低通负责（慢），所以这一项只影响推近的深度")]
    [SerializeField] private float squeezeReleaseHysteresis = 0.15f;

    [Header("目标过近（S5：锁定目标贴到相机上）")]
    [Tooltip("启用「目标过近」推近：锁定目标锚点落在相机前方且**名义机位下**的视轴深度 <\n" +
             "targetTooCloseRange 时（= 目标夹在相机与玩家之间、逼近相机），把相机推到目标内侧（玩家侧），\n" +
             "避免目标贴近平截锥 / 挡在相机与玩家之间")]
    [SerializeField] private bool enableTargetTooClosePushIn = true;

    [Tooltip("目标过近判据（米）：目标锚点到**名义机位**的视轴深度小于此值即触发（占位 2.0）")]
    [SerializeField] private float targetTooCloseRange = 2.0f;

    [Tooltip("目标过近滞回（米）：解除需要深度回升到 targetTooCloseRange + 该值以上")]
    [SerializeField] private float targetTooCloseHysteresis = 0.5f;

    [Tooltip("推过目标后留出的余量（米）：期望距离 = |玩家↔目标沿视轴距离| − 该值（占位 0.6）")]
    [SerializeField] private float targetTooCloseClearance = 0.6f;

    [Tooltip("目标过近触发驻留（秒）：名义视轴深度 < targetTooCloseRange 需连续保持该时长才推近，用于抑制玩家突刺穿过敌人后相机未跟上的瞬态半径塌缩-回弹")]
    [SerializeField] private float targetTooCloseDwell = 0.4f;

    // ==================================================================================
    //  2026-10-22：硬控强制位移期间【冻结推近】（修「破防后退时镜头不动、人物贴到镜头上」）
    //
    //  病灶（Unity-MCP 实测，ProbeLogs/guardbreak_cam_probe_*.csv）：
    //    破防脚本击退把玩家朝【相机方向】推 D 米 ⇒ 从玩家胸口朝相机方向的球形投射命中距离同步少 D
    //    ⇒ 几何挤压把轨道半径也压小 D ⇒ 相机原地不动、玩家离镜头近了 D。
    //    实测（出生点，相机背后 5m 是南墙）：半径 4.36 → 3.673（−0.69 = 击退 0.7），
    //    玩家占屏高 0.491 → 0.579；空场同样击退则半径恒 5.20、占屏高恒 0.424（镜头 1:1 跟住）。
    //    ⇒ 这不是代理没跟（dProxyPlayer ≤ 0.077），是半径被挤压吃掉。
    //
    //  做法：强制位移期间把半径冻在破防瞬间的值 ⇒ 相机随玩家一起后退；
    //    预留余量（squeezePadding 0.3 + squeezeReleaseHysteresis 0.15 = 0.45m）大于击退距离 0.35m，
    //    所以相机仍停在墙面之前，不会穿墙。真贴墙（挤压要求比冻结值再小 forcedMoveHoldReleaseMargin 以上）时
    //    放行，防穿墙优先。强制位移结束后冻结值按 forcedMoveHoldReleaseSpeed 连续退回，避免单帧跳近。
    // ==================================================================================

    [Tooltip("破防击退 / 招架反应这类「脚本强加的位移」期间冻结 S5 推近（半径保持破防瞬间的值）。\n" +
             "为什么需要：击退把玩家推向相机时，几何挤压会把半径压小同样的量 ⇒ 相机不动、玩家贴到镜头上。\n" +
             "关掉 = 回旧行为（半径跟着缩、相机原地不动）。\n" +
             "【在哪里配置】Player Camara 上的 PlayerCameraReset；改完 Ctrl+S 存场景")]
    [SerializeField] private bool holdDistanceDuringForcedMove = true;

    [Tooltip("冻结后「真贴墙」的放行余量（米）：挤压要求比冻结值再小这么多 ⇒ 放弃冻结、按引擎要求推近（防穿墙优先）")]
    [SerializeField] private float forcedMoveHoldReleaseMargin = 0.4f;

    [Tooltip("强制位移结束后冻结值退回引擎要求的速度（米/秒）：击退 0.35m ⇒ 约 0.23s 退完，不出现单帧跳近")]
    [SerializeField] private float forcedMoveHoldReleaseSpeed = 1.5f;

    // ---- S5 距离策略状态 ----
    private float desiredDistance;      // 本帧期望距离（含推近/恢复平滑）
    private bool distanceInitialized;   // 期望距离是否已起跳
    private bool squeezeActive;         // 本帧几何挤压命中中（诊断/探针用）
    private float lastSqueezeDistance;  // 最近一次几何挤压允许距离（诊断用）
    private bool targetTooCloseEngaged; // 「目标过近」滞回闩锁（诊断/探针用）
    private float targetTooCloseDwellTimer; // 「目标过近」触发前的连续驻留计时（秒）
    private float yawResumeRamp = 1f;    // 攻击 yaw 速率缓变状态（0=攻击期低速，1=平时全速），进出共用 attackYawResumeTau
    private bool hasDistanceCommand;    // 本帧是否产出期望距离
    private float pendingDistance;      // 本帧提交给 CameraBrain 的期望距离
    private bool forcedMoveHold;        // 强制位移冻结推近：本段破防是否已锁存冻结值
    private float forcedMoveHoldDistance = -1f; // 冻结的半径（破防瞬间的 desiredDistance）
    private int camDiagCount;                   // 诊断采样次数（6s / 10s 各一次）

    private void Awake()
    {
        // S1：CameraBrain 与 PlayerCameraReset 同物体（场景里的 "Player Camara"）。缺失则运行时补挂——
        // 不手改 .unity（Unity 正在运行，手改会被覆盖）；新增 [SerializeField] 字段在场景里是
        // "未序列化"状态，用代码初始值 = 占位值（交接文档 §9.5 的预期）。
        brain = GetComponent<CameraBrain>();
        if (brain == null) brain = gameObject.AddComponent<CameraBrain>();
        brain.Bind(GetComponent<CinemachineFreeLook>());
    }

    private void Start()
    {
        freeLook = GetComponent<CinemachineFreeLook>();
        playerTransform = GameObject.FindGameObjectWithTag("Player").transform;
        targetingSystem = playerTransform.GetComponent<TargetingSystem>();
        if (freeLook.Follow != null)
            followProxy = freeLook.Follow.GetComponent<CameraFollowProxy>();

        // 3C 重构后 LookAt 是独立的瞄准点（运行时创建于 Start，晚于本组件）。
        // 此处只用于进 Play 时的对齐吸附；回正目标角/遮挡判定仍以玩家根位置为准——
        // 那几处语义是"人物在哪"，不是"相机看哪儿"，不能混用瞄准点。
        aimTarget = FindObjectOfType<PlayerCameraAimTarget>();

        // 启用鼠标 Look 输入：原本由 CinemachineInputProvider(AutoEnableInputs) 启用，
        // 禁用 InputProvider 后需自行启用，否则 ReadValue 恒 0、鼠标无法转视角。
        if (lookAction != null && lookAction.action != null)
            lookAction.action.Enable();

        // 进 Play 时初始化俯仰轴到 targetY：避免从上次会话序列化值(如0.8)平滑收敛
        // 造成进 Play 瞬间 0.5 秒的相机大幅俯仰翻转（用户感知为抖动/俯冲）。
        // S1：走 CameraBrain（唯一写入者），不与 LateUpdate 的 apply 竞争。
        if (brain != null) brain.SetInitialPitch(targetY);

        // 瞄准点从默认位置(0,0,0)向玩家收敛会造成进 Play 的启动瞬态——直接吸附。
        if (aimTarget != null)
            aimTarget.SnapToPlayer();
    }

    void Update()
    {
        if (targetingSystem == null)
            GetMiddleButton();
        HandleCameraControl();
    }

    /// <summary>
    /// 取景控制流：本组件每帧只产出一次 <see cref="CameraBrain.FrameIntent"/>
    /// （谁想接管 + 本帧 yaw 建议值 + 俯仰钳制请求），由 CameraBrain 在 LateUpdate
    /// （DefaultExecutionOrder 10000，晚于 CinemachineBrain）统一 apply。
    /// 各个 return 对应「本帧只有一条分支置 pendingXxx」⇒ 一帧只有一个模式生效。
    ///
    /// S2：Lock/Acquire 分支里的 yaw 算法由「屏幕投影 P 控制」换成「方位角自动跟随」
    /// （<see cref="ApplyFraming"/>），Recover / Regain 的算法与 S1 逐字相同，只交出建议值。
    /// </summary>
    private void LateUpdate()
    {
        // 每帧重置意图（默认 Free / 不写轴）
        pendingMode = CameraBrain.CameraMode.Free;
        pendingYawWrite = CameraBrain.YawWrite.None;
        pendingYawValue = 0f;
        pendingLockPitchClamp = false;
        pendingPitchFollow = false;
        pendingPitchDelta = 0f;
        hasDistanceCommand = false;
        pendingDistance = lockDistance;

        // S5：距离策略**独立于取景分支**——距离不是「三套取景接管」之一，
        // 因此 3C 测试台压制取景（suppressFraming）时它照样生效；
        // 也因此在无目标 / 被压制 / Recover / Regain 时它都维护同一个 lockDistance。
        UpdateDistancePolicy();

        // 画幅自适应：16:10 全屏时把垂直 FOV 换算成 50.2°，保持与编辑器 16:9 相同的水平视野
        ApplyAspectFov();

        // suppressFraming：3C 测试模式（Debug3CTestMode）在运行时压制——比 enableFraming 更窄，
        // 只停用三套取景接管，中键重置（Update→GetMiddleButton）与 Y 轴钳制仍保留。
        // isResetting：中键全量重置接管中（写入在 Update 相位的 UpdateResetCamera）。
        if (!isResetting
            && targetingSystem != null && targetingSystem.HasTarget
            && enableFraming && !suppressFraming)
        {
            // 玩家被遮挡回正：锁定的目标挡在玩家身前（玩家被挡住、看得见图标看不见人）时，
            // 快速回正视角到"相机在玩家背后"——优先于出屏回拉/取景修正（这两者都只保证
            // BOSS 在屏幕内，不保证玩家可见）。
            if (playerFrontRecovering)
            {
                UpdatePlayerFrontRecover();
            }
            else if (enablePlayerFrontRecover && TryStartPlayerFrontRecover())
            {
                pendingMode = CameraBrain.CameraMode.Recover; // 本帧只标记，yaw 从下一帧开始插值
            }
            // 出屏回拉优先：BOSS 投影越出屏幕时，自动跟随（同样基于屏幕投影/方位角）会在背后半球
            // 无定义 + 低通滞后振荡，交由方位角直达的梯形速度模式接管，回到钳制矩形内再交还
            else if (enableOffscreenPull && TryOffscreenPull())
            {
                // TryOffscreenPull 内部置 pendingMode = Regain 与 AddDelta 意图
            }
            else
            {
                // S2：Lock/Acquire 的 yaw = 鼠标输入（InputProvider 直写）+ 本方法产出的自动跟随增量
                ApplyFraming();

                // S3：锁定态的 pitch 由「目标竖直夹角」自动驱动（产出增量，由 CameraBrain 统一 apply + 夹取）。
                // 只挂在 Lock/Acquire 这一支上 ⇒ Recover / Regain / Free 都不自动驱动俯仰（母本 §四 S3 第 2 条）。
                // ★ 2026-10-13：攻击/卡肉期间跳过——攻击 root motion 会让"目标竖直夹角"剧烈变化，
                //   自动俯仰追着跑 = 机位前后/上下晃（用户报的"前后晃动"之一）。攻击期间俯仰保持不动。
                if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
                bool busyForPitch = followProxy != null && (followProxy.IsPlayerAttacking || followProxy.IsPlayerDodging
                    || followProxy.IsPlayerForcedDisplacement                       // 2026-10-22：破防击退期俯仰也别动
                    || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen));
                if (!busyForPitch) ApplyPitchFollow();

                // A2：锁定时 Y 轴钳下限（防鼠标上滑把相机压到玩家脚下），
                // 但 BOSS 投影完全出屏时豁免（玩家自由调俯仰找回 BOSS）。
                // 它在 CameraBrain 里排在自动 pitch 之后 ⇒ 仍是「本帧最后一句话」（S3 不改这条语义）
                ApplyYawClamp();
            }
        }

        // S2：本帧不由自动跟随（Lock/Acquire）产生 yaw 时，把方位角滞后滤波器置为「未初始化」——
        // 下一帧重新进入自动跟随时用当帧误差起跳，不会端出 Recover/Regain 转动前的陈旧误差。
        if (pendingMode != CameraBrain.CameraMode.Lock && pendingMode != CameraBrain.CameraMode.Acquire)
        {
            yawLagInitialized = false;
            lastYawErrDeg = ComputeYawErrDeg(); // 几何误差照实写，探针在任何模式下都有真值
            lastAutoYawRateDeg = 0f;            // 本帧 yaw 不是自动跟随产出的 → 速率必然是 0
            bool pitchInFrontIgnored;           // S3：竖直夹角同样照实写（任何模式下都是几何量）
            lastPitchErrDeg = ComputePitchErrDeg(out pitchInFrontIgnored);

            // 构图偏置：非自动跟随期间（Free / Recover / Regain / 抑制取景）缓慢回零，
            // 避免解锁或模式切换后残留一个"歪"的目标方位角（下次锁定瞬间甩镜头）。
            compositionBiasIntegral = Mathf.MoveTowards(compositionBiasIntegral, 0f, 60f * Time.deltaTime);
            compositionBiasDeg = compositionBiasIntegral;
            // 2026-10-14：离开自动跟随（Free / Recover / Regain / 被压制）后，下次进入 Lock/Acquire
            // 必须把构图参考值重新锚到当帧 BOSS 屏 X（无扰切换）——否则会拿上段残留的参考值做阶跃响应。
            compositionReanchor = true;
        }

        // 启动镜头诊断（2026-10-23）：6s / 10s 各打一次，用于核对「打包 vs 编辑器」的 screen/aspect/FOV/轨道半径。
        if (camDiagCount < 2 && Time.unscaledTime > 6f + camDiagCount * 4f)
        {
            camDiagCount++;
            if (mainCam == null) mainCam = Camera.main;
            float orbit1 = (freeLook != null && freeLook.m_Orbits != null && freeLook.m_Orbits.Length > 1)
                ? freeLook.m_Orbits[1].m_Radius : -1f;
            float camDist = (mainCam != null && playerTransform != null)
                ? Vector3.Distance(mainCam.transform.position, playerTransform.position) : -1f;
            string camPosStr = mainCam != null ? mainCam.transform.position.ToString("F2") : "-";
            string playerPosStr = playerTransform != null ? playerTransform.position.ToString("F2") : "-";
            Debug.Log("[CamDiag " + camDiagCount + "] screen=" + Screen.width + "x" + Screen.height
                      + " aspect=" + (mainCam != null ? mainCam.aspect : -1f).ToString("F3")
                      + " fov=" + (mainCam != null ? mainCam.fieldOfView : -1f).ToString("F1")
                      + " orbit1=" + orbit1.ToString("F3")
                      + " desired=" + DesiredDistance.ToString("F3")
                      + " camDist=" + camDist.ToString("F3")
                      + " camPos=" + camPosStr
                      + " playerPos=" + playerPosStr
                      + " timeScale=" + Time.timeScale.ToString("F2"));
        }

        brain.SubmitFrameIntent(new CameraBrain.FrameIntent
        {
            desiredMode = pendingMode,
            yawWrite = pendingYawWrite,
            yawValue = pendingYawValue,
            hasPitchLockClamp = pendingLockPitchClamp,
            pitchLockMin = yMinLocked,
            hasPitchFollow = pendingPitchFollow,
            pitchDelta = pendingPitchDelta,
            hasDistanceCommand = hasDistanceCommand,
            desiredDistance = pendingDistance
        });
    }

    /// <summary>
    /// 锁定时的 Y 轴（俯仰）下限钳制：
    /// 鼠标上滑（delta.y 为正 + Invert=1）会把 Y 轴推到 0（底部 rig height=0）→ 相机贴地只看到玩家胯部。
    /// 锁定时把 m_YAxis 钳在 yMinLocked（0.35，相机高度约 0.9m，可低视角但不贴地）。
    /// BOSS 投影完全出屏（|rawX|>1 或 |rawY|>1）时豁免——玩家自由调俯仰找回 BOSS。
    /// </summary>
    private void ApplyYawClamp()
    {
        if (mainCam == null)
            mainCam = Camera.main;
        if (mainCam == null) return;

        Vector3 enemyPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        Vector3 screenPos = mainCam.WorldToScreenPoint(enemyPos);
        bool onScreen = screenPos.z > 0
            && Mathf.Abs((screenPos.x / Screen.width) * 2f - 1f) <= 1f
            && Mathf.Abs((screenPos.y / Screen.height) * 2f - 1f) <= 1f;

        // S1：不直接写轴——只发出钳制请求，由 CameraBrain 在 apply 时刻重新判值（同帧同值）。
        pendingLockPitchClamp = onScreen;
    }

    // ==================================================================================
    //  S5 距离策略实现
    // ==================================================================================

    /// <summary>
    /// 画幅自适应：按当前屏幕宽高比换算垂直 FOV，使**水平视野**与参考画幅（1920×1080）一致。
    /// 16:9（1.778）→ 45°（不变）；16:10（1.600）→ 约 50.2°；21:9（2.333）→ 约 35°。
    /// 只写 FreeLook 的 Lens，不改轨道半径/构图偏置；关掉开关即恢复原始 45°。
    /// </summary>
    private void ApplyAspectFov()
    {
        if (!adaptFovToAspect) return;
        if (freeLook == null) freeLook = GetComponent<CinemachineFreeLook>();
        if (freeLook == null) return;
        if (mainCam == null) mainCam = Camera.main;

        float aspect = mainCam != null
            ? mainCam.aspect
            : (float)Screen.width / Mathf.Max(1, Screen.height);
        if (aspect < 0.1f) return;

        float refHalf = Mathf.Tan(referenceVerticalFov * 0.5f * Mathf.Deg2Rad);
        float targetFov = 2f * Mathf.Atan(refHalf * (referenceAspect / aspect)) * Mathf.Rad2Deg;
        freeLook.m_Lens.FieldOfView = targetFov;
    }

    /// <summary>
    /// S5 距离策略（每帧一次，与取景分支解耦）：算出本帧<b>期望距离</b>并提交给 CameraBrain 统一 apply。
    ///
    /// 名义值 = <see cref="lockDistance"/>（占位 5.2）——<b>只可能被推近，永不被拉远</b>。
    /// 两条例外：① <see cref="ComputeSqueezeDistance"/>（几何挤压：墙体/地面）
    ///          ② <see cref="ComputeTargetTooCloseDistance"/>（目标贴到相机上）
    /// 两者取 min，再夹到 [<see cref="minDistance"/>, <see cref="lockDistance"/>]。
    ///
    /// 【平滑 = 进快出慢】推近当帧生效（防穿墙优先），恢复走一阶低通
    /// （时间常数 <see cref="distanceReleaseTau"/>）。于是期望距离的时序是
    /// 「单调下跳 + 指数恢复」，**结构上不可能振荡**（母本 §五 验收要求「不振荡」）。
    ///
    /// 【为什么没有反馈回路】两个触发源的判据只用几何量（射线命中距离 / 目标在**名义机位**下的
    /// 视轴深度），都不读本帧命令值 ⇒ 命令不会改变判据 ⇒ 不存在「推近→判据翻转→回弹」的自激。
    /// </summary>
    private void UpdateDistancePolicy()
    {
        float nominal = Mathf.Max(0.1f, lockDistance);

        float squeeze = enableGeometrySqueeze ? ComputeSqueezeDistance(nominal) : nominal;
        float tooClose = enableTargetTooClosePushIn ? ComputeTargetTooCloseDistance(nominal) : nominal;

        float allowed = Mathf.Min(nominal, Mathf.Min(squeeze, tooClose));
        allowed = Mathf.Clamp(allowed, Mathf.Min(minDistance, nominal), nominal);

        // ★ 2026-10-22：破防击退/招架反应的强制位移期间冻结推近（详见 holdDistanceDuringForcedMove 注释）
        allowed = ApplyForcedMoveDistanceHold(allowed, nominal);

        if (!distanceInitialized)
        {
            desiredDistance = allowed;
            distanceInitialized = true;
        }
        else if (allowed < desiredDistance)
        {
            desiredDistance = allowed; // 进：当帧生效
        }
        else
        {
            float tau = Mathf.Max(distanceReleaseTau, 1e-3f);
            float alpha = 1f - Mathf.Exp(-Time.deltaTime / tau);
            desiredDistance += (allowed - desiredDistance) * alpha; // 出：一阶低通
            if (allowed - desiredDistance < 0.005f) desiredDistance = allowed;
        }

        hasDistanceCommand = true;
        pendingDistance = desiredDistance;
    }

    /// <summary>
    /// 强制位移（破防击退 / 招架反应：<see cref="CameraFollowProxy.IsPlayerForcedDisplacement"/>）期间的推近冻结。
    /// 返回本帧实际允许的距离：强制位移中 = max(引擎要求, 破防瞬间冻结值)，这样半径不会被击退「吃掉」，
    /// 相机随玩家一起后退（修复「镜头不动、人物贴镜头」）。
    /// 三个出口：① 真贴墙（引擎要求比冻结值低 forcedMoveHoldReleaseMargin 以上）→ 放行，防穿墙优先；
    /// ② 强制位移结束 → 冻结值按 forcedMoveHoldReleaseSpeed 连续退回引擎要求（不单帧跳近）；
    /// ③ 开关关闭 → 完全旧行为。
    /// </summary>
    private float ApplyForcedMoveDistanceHold(float allowed, float nominal)
    {
        if (!holdDistanceDuringForcedMove) return allowed;
        if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
        bool forced = followProxy != null && followProxy.IsPlayerForcedDisplacement;

        if (forced)
        {
            if (!forcedMoveHold)
            {
                forcedMoveHold = true;
                float start = desiredDistance > 0f ? desiredDistance : allowed;
                forcedMoveHoldDistance = Mathf.Clamp(start, Mathf.Min(minDistance, nominal), nominal);
            }
            if (allowed < forcedMoveHoldDistance - Mathf.Max(0.05f, forcedMoveHoldReleaseMargin))
                forcedMoveHoldDistance = allowed;   // 真贴墙：放弃冻结（防穿墙优先）
            return Mathf.Max(allowed, forcedMoveHoldDistance);
        }

        if (forcedMoveHold)
        {
            float speed = Mathf.Max(0.05f, forcedMoveHoldReleaseSpeed);
            forcedMoveHoldDistance = Mathf.MoveTowards(forcedMoveHoldDistance, allowed, speed * Time.deltaTime);
            if (forcedMoveHoldDistance <= allowed + 0.001f)
            {
                forcedMoveHoldDistance = -1f;
                forcedMoveHold = false;
            }
            return Mathf.Max(allowed, forcedMoveHoldDistance);
        }

        return allowed;
    }

    /// <summary>
    /// 几何挤压（S5 例外①）：从玩家胸口沿「当前相机方向」球形投射，取最近的**环境**命中
    /// ⇒ 允许距离 = 命中距离 − <see cref="squeezePadding"/>。
    ///
    /// 【为什么忽略法线朝上的命中】这是 S2 已定位的冲刺振荡根因的定点修复：
    /// CinemachineCollider 当年把 300×300 的地板当遮挡物，相机俯视 Proxy 时视线必然穿过地面平面，
    /// 于是相机被高频推挤。本探测把法线 Y &gt; <see cref="squeezeFloorNormalY"/> 的命中一律忽略，
    /// 墙壁（法线水平）照常生效。
    ///
    /// 【排除玩家与锁定目标】玩家胸口在玩家自己的碰撞体里（起点即命中，distance≈0）；
    /// 锁定目标贴到相机的场景由例外②单独处理，避免两套规则互相打架。
    ///
    /// 返回允许距离；未命中返回 <paramref name="nominal"/>。
    /// </summary>
    private float ComputeSqueezeDistance(float nominal)
    {
        squeezeActive = false;
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || playerTransform == null) return nominal;

        Vector3 pivot = playerTransform.position + Vector3.up * playerChestHeight;
        Vector3 toCam = mainCam.transform.position - pivot;
        float dist = toCam.magnitude;
        if (dist < 0.2f) return nominal; // 相机几乎压在玩家身上：无方向可言，放弃本帧

        Vector3 dir = toCam / dist;
        float probeLength = nominal + squeezeProbeRadius;
        RaycastHit[] hits = Physics.SphereCastAll(
            pivot, squeezeProbeRadius, dir, probeLength, squeezeCollideMask, QueryTriggerInteraction.Ignore);

        float best = -1f;
        for (int i = 0; i < hits.Length; i++)
        {
            RaycastHit h = hits[i];
            if (h.collider == null) continue;
            if (h.distance <= 0.01f) continue;                        // 起点已在碰撞体内（玩家自己等）
            if (h.normal.y > squeezeFloorNormalY) continue;            // 地面/坡面：忽略（振荡根因）
            if (IsPlayerCollider(h.collider)) continue;
            if (IsLockedTargetCollider(h.collider)) continue;
            float allowed = h.distance - squeezePadding;
            if (best < 0f || allowed < best) best = allowed;
        }

        if (best < 0f)
        {
            lastSqueezeDistance = -1f;
            return nominal;
        }

        squeezeActive = true;
        lastSqueezeDistance = best;
        // 进入滞回：障碍边缘抖动时不要立刻放开（放开由外层的一阶低通负责，慢）
        return Mathf.Max(best - squeezeReleaseHysteresis, Mathf.Min(minDistance, nominal));
    }

    /// <summary>
    /// 「目标过近」（S5 例外②）：锁定目标锚点落在相机前方、且**名义机位下**的视轴深度
    /// 小于 <see cref="targetTooCloseRange"/>（米）时，判定目标夹在相机与玩家之间 / 逼近相机
    /// （典型：突刺/冲刺穿过敌人后，敌人在玩家背后、离相机很近）。
    /// 处理：把期望距离压到 |玩家↔目标沿视轴距离| − <see cref="targetTooCloseClearance"/>，
    /// 即把相机推到目标**内侧**（玩家侧），使目标不再贴近平截锥、不再挡在相机与玩家之间。
    ///
    /// 【判据用名义机位】dNominal = lockDistance + a（a = 目标沿视轴相对玩家的位置，负 = 在玩家背后）。
    /// 它只依赖几何，不依赖本帧命令值 ⇒ 命令不会让判据翻转（无自激）。滞回由
    /// <see cref="targetTooCloseEngaged"/> + <see cref="targetTooCloseHysteresis"/> 提供。
    /// </summary>
    private float ComputeTargetTooCloseDistance(float nominal)
    {
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || playerTransform == null
            || targetingSystem == null || !targetingSystem.HasTarget || targetingSystem.CurrentTarget == null)
        {
            targetTooCloseEngaged = false;
            targetTooCloseDwellTimer = 0f;
            return nominal;
        }

        Vector3 anchor = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;

        Vector3 camFwd = mainCam.transform.forward;
        float a = Vector3.Dot(anchor - playerTransform.position, camFwd); // 目标沿视轴相对玩家（负 = 玩家背后）
        float dNominal = nominal + a;                                     // 名义机位下目标到相机的视轴深度

        // ★ 2026-10-13 攻击/闪避/卡肉期间【保持现状】（不 engage 也不 release）。
        //   自动分诊实测：基线连段里 dNominal 因攻击 step-in 反复越过 targetTooCloseRange
        //   ⇒ 半径在 5.20 ↔ 2.20 之间反复塌缩、机位单帧跳 0.1~0.6m（用户报的"前后晃动"）。
        //   攻击时玩家主动贴脸是预期行为，不该让镜头跟着推近；一次攻击内保持状态，退出后按滞回正常判定。
        if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
        if (followProxy != null && (followProxy.IsPlayerAttacking || followProxy.IsPlayerDodging
            || followProxy.IsPlayerForcedDisplacement                            // 2026-10-22：破防击退期保持现状
            || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen)))
        {
            if (!targetTooCloseEngaged) { targetTooCloseDwellTimer = 0f; return nominal; }
            return Mathf.Clamp((-a) - targetTooCloseClearance, Mathf.Min(minDistance, nominal), nominal);
        }

        if (!targetTooCloseEngaged)
        {
            if (dNominal < targetTooCloseRange)
            {
                targetTooCloseDwellTimer += Time.deltaTime;
                if (targetTooCloseDwellTimer >= targetTooCloseDwell)
                {
                    targetTooCloseEngaged = true;
                    targetTooCloseDwellTimer = 0f;
                }
            }
            else
            {
                targetTooCloseDwellTimer = 0f;
            }
        }
        else if (dNominal > targetTooCloseRange + Mathf.Max(0f, targetTooCloseHysteresis))
        {
            targetTooCloseEngaged = false;
            targetTooCloseDwellTimer = 0f;
        }

        if (!targetTooCloseEngaged) return nominal;

        float desired = (-a) - targetTooCloseClearance; // 推到目标内侧
        return Mathf.Clamp(desired, Mathf.Min(minDistance, nominal), nominal);
    }

    /// <summary>命中体是否属于玩家（含子物体）。</summary>
    private bool IsPlayerCollider(Collider c)
    {
        if (playerTransform == null) return false;
        Transform t = c.transform;
        return t == playerTransform || t.IsChildOf(playerTransform);
    }

    /// <summary>命中体是否属于当前锁定目标（含子物体）。</summary>
    private bool IsLockedTargetCollider(Collider c)
    {
        if (targetingSystem == null || targetingSystem.CurrentTarget == null) return false;
        Transform t = c.transform;
        Transform target = targetingSystem.CurrentTarget;
        return t == target || t.IsChildOf(target);
    }

    /// <summary>
    /// 锁定取景（S2）：<b>yaw = 鼠标输入 + 自动跟随</b>，本方法只产出【自动跟随增量】。
    ///
    /// 【为什么"相加"是天然成立的】鼠标由 <c>CinemachineInputProvider</c> 直接写 <c>m_XAxis</c>；
    /// <see cref="CameraBrain"/> 的执行顺序（10000）晚于 CinemachineBrain（0），
    /// <c>YawWrite.AddDelta</c> 把这一个增量【加】在 InputProvider 已经写好的值上。
    /// 所以这里绝不能写 SetAbsolute——那才会把鼠标输入抹掉。
    ///
    /// 【自动跟随四步】照抄母本 §四 S2：
    ///   1) 输入 = <c>SignedAngle(camFwd, toTarget, Vector3.up)</c>，±180° 环绕空间（绝不相减）；
    ///   2) 滞后 = 一阶低通，时间常数 <c>autoYawLagTau</c>（按最短角差递推，跨 ±180° 不跳变）；
    ///   3) 死区 = |滞后后误差| &lt; <c>autoDeadzone</c>（度）→ 本帧增量为 0；
    ///   4) 速率上限 = |增量| ≤ <c>maxAutoYawRate</c> × dt。
    /// 理想增量取「滞后误差本身」＝把敌人拉回视轴；死区决定什么时候停手。目标口径见母本 §八.2。
    ///
    /// 【手动让位】玩家转视角（平滑输入超过 turnThreshold，与 Regain/Recover 同一口径）→
    /// 自动跟随暂停 manualReleaseDelay 秒。相加语义下不存在"打架"，暂停只是不去抢镜头；
    /// 探针的 manualYawActive 列就是这个让位状态，让位期间 autoYawRate 必然为 0。
    ///
    /// 【Acquire 混合】刚锁定 / 换目标后的 acquireBlendTime 内，增量按线性权重 0→1 淡入，
    /// 避免刚锁上就甩镜头（母本 §五 acquireBlendTime 的用途）。
    /// </summary>
    private void ApplyFraming()
    {
        if (mainCam == null)
            mainCam = Camera.main;
        if (mainCam == null) return;

        // Acquire / Lock 标签 + 淡入窗口：刚获得/换目标后的 acquireBlendTime 内标记为 Acquire
        // （探针可区分"刚锁上"与"稳定锁定"），同时把这段时间当作自动跟随增量的淡入窗口。
        if (targetingSystem.CurrentTarget != lastAcquiredTarget)
        {
            lastAcquiredTarget = targetingSystem.CurrentTarget;
            targetAcquiredTime = Time.time;
            yawLagInitialized = false; // 新目标：滞后状态重新起跳，不继承上一个目标的误差
        }
        // 2026-10-12 构图（问题 1）：先按"玩家/BOSS 屏幕 X"更新方位角偏置，本帧误差里就会带上它。
        UpdateCompositionBias();

        float sinceAcquire = Time.time - targetAcquiredTime;
        pendingMode = (sinceAcquire < acquireBlendTime)
            ? CameraBrain.CameraMode.Acquire
            : CameraBrain.CameraMode.Lock;
        float acquireWeight = acquireBlendTime > 1e-4f ? Mathf.Clamp01(sinceAcquire / acquireBlendTime) : 1f;

        // ---- 手动让位（母本 §四 S2 第 5 条）----
        bool playerTurning = smoothedLook.magnitude > turnThreshold;
        if (playerTurning)
        {
            manualOverride = true;
            manualOverrideUntil = Time.time + manualReleaseDelay;
        }
        else if (manualOverride && Time.time >= manualOverrideUntil)
        {
            manualOverride = false; // 消散期结束，自动跟随恢复
        }
        bool autoPaused = ManualYawActive; // 与探针 manualYawActive 列同口径

        // ★ 2026-10-13 问题①终收口：攻击/卡肉期【阻尼跟随】（不冻结——冻结=解除时几何已漂、必然甩头追赶，
        //   与规格 §7 反例同构）。攻击期自动跟随速率压到 maxAutoYawRate×attackYawRateScale（低速跟踪）：
        //   吸附旋转/位移被慢速跟随滤平，相机持续小幅跟踪目标 ⇒ 解除时残余误差小、无甩头无振荡。
        //   低通照常运行（连续跟踪）；速率按 yawResumeRamp 一阶缓变进出。只压攻击/卡肉，不压闪避。
        if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
        bool attackLockedYaw = followProxy != null && (followProxy.IsPlayerAttacking
            || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen));
        {
            float rampTargetYaw = attackLockedYaw ? 0f : 1f;
            yawResumeRamp += (rampTargetYaw - yawResumeRamp) * (1f - Mathf.Exp(-Time.deltaTime / Mathf.Max(attackYawResumeTau, 0.001f)));
        }
        // ★ 2026-10-15 问题①：攻击阻尼按【锁定目标水平距离】淡出 ——
        //   贴身（≤ closeAssistNearDistance）时攻击期不阻尼、相机全速跟住环绕的 BOSS；
        //   常规交战距离（≥ closeAssistFarDistance）保持 attackYawRateScale ⇒ 空挥修复行为逐字不变。
        //   （阻尼同时作用于 gain / 速率上限 / 低通 τ，见下方 lagTau 与 rateCap；三者一起淡出才追得上。）
        float closeAssistBlend = 0f;
        if (closeAssistFarDistance > closeAssistNearDistance + 1e-4f)
        {
            float planarDist = TargetPlanarDistance();
            closeAssistBlend = Mathf.Clamp01(
                (closeAssistFarDistance - planarDist) / (closeAssistFarDistance - closeAssistNearDistance));
        }
        float yawRateScale = Mathf.Lerp(attackYawRateScale, 1f, Mathf.Max(yawResumeRamp, closeAssistBlend));

        // ---- 1) 自动跟随输入：方位角误差（±180° 环绕空间）----
        float yawErr = ComputeYawErrDeg(); // 探针 yawErrDeg 与算法共用同一个原始误差
        lastYawErrDeg = yawErr;

        float dt = Time.deltaTime;
        // 低通滞后随攻击阻尼同步放慢（/yawRateScale）：攻击期低通时间常数变长 ⇒ smoothedYawErr
        // 不追瞬态误差 ⇒ 解除后无「滞后误差扛过零」的过冲振荡（2026-10-13 实测攻击后振荡的根因）。
        float lagTau = brain != null ? brain.AutoYawLagTau : 0f;
        lagTau /= Mathf.Max(yawRateScale, 0.05f);
        float deadzone = brain != null ? brain.AutoDeadzone : 0f;
        float maxRate = brain != null ? brain.MaxAutoYawRate : 0f;

        // ---- 2) 滞后：一阶低通（按最短角差递推，±180° 环绕处不绕远路）----
        if (!yawLagInitialized)
        {
            smoothedYawErr = yawErr;
            yawLagInitialized = true;
        }
        {
            float lagAlpha = lagTau > 1e-4f ? 1f - Mathf.Exp(-dt / lagTau) : 1f;
            smoothedYawErr += Mathf.DeltaAngle(smoothedYawErr, yawErr) * lagAlpha;
        }

        // ---- 3) 死区 + 比例增益 + 4) 速率上限 + Acquire 淡入 ----
        // 【控制律】角速度 = 比例增益 × 滞后误差（量纲 1/s），再夹到 ±maxAutoYawRate；
        // 本帧增量 = 角速度 × dt（与帧率无关）。
        //
        // ★ 2026-10-12 修复「锁定后视角左右来回晃动」（实战复现 → 脚本化定量复现）：
        //   原实现是 delta = Clamp(smoothedYawErr, ±maxRate*dt)，
        //   把【误差（度）】当成【本帧增量（度）】使用 = 死拍（deadbeat）控制，
        //   隐含比例增益 = 1/dt：60fps 下 60/s、316fps 下 316/s，是回路滞后时间常数倒数的
        //   100 倍以上。于是只要 |误差| ≥ maxRate*dt（316fps 下仅 0.63°、60fps 下 3.33°）
        //   控制器就输出饱和 200°/s ⇒ 回路里的滞后（误差低通 autoYawLagTau 0.12s + 相机姿态
        //   滞后）必然把误差扛过零 → 反向再饱和 ⇒ 继电器极限环。
        //   实测（BOSS 侧移 1.2m/0.4Hz）：轴摆幅 56.5°、autoYawRate 撞 ±200 上限 76% 帧、
        //   误差 ±5.7° 反复穿零；静止时却完全稳定（说明是增益过高 + 饱和，不是数据/符号错）。
        //   现在改为显式比例增益 ⇒ 误差进入线性区（|误差| < maxRate/gain）后不再饱和，
        //   回路时间常数 = 1/(gain × 被控对象增益)，与帧率无关。
        // ★ 2026-10-14 修复「首次自动锁定巨幅抖动 / 远距离更明显」——根因是【滞后 + 饱和】过冲：
        //   用户 F8 实测（距 BOSS 23m 自动锁定）：yawErr 从 +34° 穿零那一帧角速度仍有 +190°/s，
        //   误差低通 τ=0.12s 让这个速度又维持了 ~0.1s ⇒ **过冲 23.5°**，然后反号再来一次
        //   （1.7s 内 yawErr 6 次换向；20~30m 段换向率 3.87 次/秒，10~15m 段只有 0.08 次/秒）。
        //   物理上：本环是「积分器被控对象（转轴 1° = 误差减 1°）+ 一阶滞后」，纯比例增益在
        //   速率饱和区等效继电器 ⇒ 必过冲。
        //   修法 = 【到达限速】(kinematic arrival)：滞后 τ 期间还会继续转的量必须小于剩余误差，
        //   即 rate ≤ (|真实误差| − 死区) / τ。与比例项、速率上限取 min：
        //     · 大误差：maxRate 生效 ⇒ 全速快转（用户期望的"先快速转向 BOSS"）
        //     · 接近死区：限速自动收尾 ⇒ 减速、不过冲（用户期望的"抵达中心边界后变缓"）
        //   只用真实误差（cd 几何量，无噪声）做收尾判据；比例项仍吃低通值以抗抖动。
        float delta = 0f;
        if (!autoPaused && Mathf.Abs(smoothedYawErr) >= deadzone)
        {
            // 增益与速率上限同步阻尼（×yawRateScale）：攻击/恢复期整环放慢 ⇒ 环时间常数 1/(gain×scale)
            // 长于低通滞后 0.12s ⇒ 过阻尼，大瞬态（攻击吸附位移）不再过冲振荡。
            float gain = brain != null ? brain.YawFollowGain : 0f;
            float rateDemand = gain * yawRateScale * smoothedYawErr;
            float rateCap = maxRate * yawRateScale;
            // 到达限速：把「滞后τ内还会继续转」的量从剩余误差里预留出来（τ 与阻尼同步放大）
            float arrivalCap = Mathf.Max(0f, Mathf.Abs(yawErr) - deadzone) / Mathf.Max(lagTau, 0.02f);
            rateCap = Mathf.Min(rateCap, arrivalCap);
            float rate = Mathf.Clamp(rateDemand, -rateCap, rateCap);
            delta = rate * dt * acquireWeight;
        }

        // 探针：本帧实际生效的自动偏航角速度（度/秒；让位/死区内为 0）
        lastAutoYawRateDeg = dt > 1e-5f ? delta / dt : 0f;

        if (delta != 0f)
        {
            pendingYawWrite = CameraBrain.YawWrite.AddDelta;
            pendingYawValue = delta;
        }
    }

    /// <summary>
    /// 锁定态自动 pitch（S3 / 母本 §四 S3 第 1、3 条）：<b>俯仰目标由「目标点相对相机的竖直夹角」决定</b>。
    ///
    /// 【为什么用夹角而不是屏幕坐标】母本第 1 条写的就是"竖直夹角"；而针孔相机有恒等式
    /// <c>ndcY = tan(θ_v) / tan(FOV/2)</c>（θ_v = 目标相对视线的竖直夹角，屏幕中心为主点）。
    /// 于是"把竖直夹角归零"与"把目标放在屏幕竖直中心"是同一件事——验收指标
    /// （锁定段 ndcTargetY P90 ≤ 0.25）因此是结构性成立，而不是调出来的。
    ///
    /// 【控制律】ΔY = −pitchFollowGain × ndcEquiv × dt（一阶积分收敛），
    /// 先过死区 <see cref="CameraBrain.PitchDeadzone"/>（|ndcEquiv| ≤ 死区 → 本帧不驱动）。
    /// 2026-10-11 在 Play 内实测扫轴：轴越大相机越高、同一目标在画面越靠上 ⇒ dNdcY/dY ≈ +1.4~3，
    /// 所以取负号构成负反馈；闭环极点 = −gain × dNdcY/dY &lt; 0 ⇒ 无过冲，时间常数 ≈ 0.2s。
    /// 增量由 <see cref="CameraBrain"/> 加在当前 Y（鼠标 InputProvider 已写过的值）上并夹进
    /// [pitchMin, pitchMax]，所以鼠标输入与自动 pitch 同样是「相加」。
    ///
    /// 【手动让位（第 3 条）】与 yaw 同一套语义：同一个 <c>manualOverride</c> 闩锁 + <c>manualReleaseDelay</c>
    /// 释放延迟。判定里显式写了"鼠标 Y 输入超阈值"；因为 |y| ≤ |look|，它其实已被 yaw 那条 magnitude 判定
    /// 包含，保留是为了让第 3 条在代码里可读可查（阈值沿用 turnThreshold，见母本 §五）。
    ///
    /// 【边界】目标在相机背后（local.z ≤ 0）时竖直夹角无定义（投影发散）⇒ 本帧不驱动，交给出屏回拉/yaw。
    /// Acquire 窗口内不做淡入：母本 S3 没有这条规格，淡入属"手感取值"（母本 §六 延后项）。
    /// </summary>
    private void ApplyPitchFollow()
    {
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || brain == null) return;

        bool inFront;
        float pitchErrDeg = ComputePitchErrDeg(out inFront);
        lastPitchErrDeg = pitchErrDeg;
        if (!inFront) return;

        // 竖直夹角 → NDC 同量纲（针孔相机恒等式；小角 ≈ θ/(FOV/2)，全角域用 tan 才精确）
        float tanHalfFov = Mathf.Tan(mainCam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        if (tanHalfFov < 1e-6f) return;
        float ndcEquiv = Mathf.Tan(pitchErrDeg * Mathf.Deg2Rad) / tanHalfFov;

        // 死区（S3.1 决策 2-A）：目标已经落在画面竖直中央的容许带内就不再驱动。
        // 语义与 yaw 的 autoDeadzone 一致（进带即归零）⇒ 把目标【保持在带内】，而不是【钉在正中】（母本 §八.2）。
        // 宽度由 CameraBrain.pitchDeadzone 配置（NDC 量纲，与验收指标 ndcTargetY 同口径）；0 = 关闭死区。
        float deadzone = brain.PitchDeadzone;
        if (deadzone > 0f && Mathf.Abs(ndcEquiv) <= deadzone) return;

        // 手动让位：与 yaw 同一套闩锁与释放延迟（manualOverride 在 ApplyFraming 里刚更新过）
        bool manualPitchActive = manualOverride || Mathf.Abs(smoothedLook.y) > turnThreshold;
        if (manualPitchActive) return;

        pendingPitchFollow = true;
        pendingPitchDelta = -brain.PitchFollowGain * ndcEquiv * Time.deltaTime;
    }

    /// <summary>
    /// 出屏回拉（方位角直达模式）：BOSS 投影越出屏幕边缘时接管水平修正。
    /// 为什么不用屏幕投影 P 控制：① BOSS 在相机背后半球（z<=0）时投影无定义
    /// （P 控制路径直接 return——修正器死区）；② z 过零附近投影坐标发散（rawX 可达
    /// ±5 以上），叠加 screenSmooth 低通滞后 + 高增益，形成滞后过冲振荡——突刺穿过
    /// BOSS 时表现为相机高速转 2~3 圈才找回。
    /// 做法：直接用世界坐标算视线与 BOSS 方位的最短角差（SignedAngle 恒在 ±180° 内，
    /// 物理上不可能绕圈），以加速度斜坡 + 速度上限平滑旋转回视轴；BOSS 回到钳制矩形
    /// 内后交还 ApplyFraming（边界内收语义不变）。符号与 P 控制一致（角差>0=BOSS 在
    /// 视线顺时针侧 → m_XAxis 增加），模式切换无方向跳变。
    /// 返回 true = 本帧由回拉接管（调用方跳过 ApplyFraming）。
    /// </summary>
    private bool TryOffscreenPull()
    {
        if (mainCam == null)
            mainCam = Camera.main;
        if (mainCam == null) return false;

        Vector3 enemyPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        Vector3 screenPos = mainCam.WorldToScreenPoint(enemyPos);
        float rawX = (screenPos.x / Screen.width) * 2f - 1f;
        bool offscreen = screenPos.z <= 0f || Mathf.Abs(rawX) > 1.02f;

        if (!pulling)
        {
            if (!offscreen) return false;
            // 手动优先：玩家正在转视角（或消散期内）不抢
            if (smoothedLook.magnitude > turnThreshold || manualOverride) return false;
            pulling = true;
            pullSpeed = 0f; // 加速度斜坡起转，无瞬间角速度突变
            Debug.Log($"[FramingPull] 进入回拉 rawX={rawX:F2} z={screenPos.z:F2}");
        }
        else
        {
            // 手动让位：挂起期间不旋转，交还 ApplyFraming 维护追踪与 manualOverride
            if (smoothedLook.magnitude > turnThreshold)
            {
                manualOverride = true;
                manualOverrideUntil = Time.time + manualReleaseDelay;
                pullSpeed = 0f;
                return false;
            }
            if (manualOverride) return false;

            // 已回到屏内钳制矩形附近 → 交还 P 控制。
            // 垂直方向不参与判定：归玩家鼠标，与现有取景语义一致
            bool backIn = screenPos.z > 0f && Mathf.Abs(rawX) <= clampWidth + 0.1f;
            if (backIn)
            {
                pulling = false;
                pullSpeed = 0f;
                Debug.Log($"[FramingPull] 退出回拉 rawX={rawX:F2}");
                return false;
            }
        }

        // 最短角差（±180° 内）：视线指向 BOSS 需要的旋转量。正=BOSS 在视线顺时针侧
        Vector3 camFwd = mainCam.transform.forward; camFwd.y = 0f;
        Vector3 toBoss = enemyPos - mainCam.transform.position; toBoss.y = 0f;
        if (camFwd.sqrMagnitude < 0.0001f || toBoss.sqrMagnitude < 0.0001f) return false;
        camFwd.Normalize();
        toBoss.Normalize();
        float angleError = Vector3.SignedAngle(camFwd, toBoss, Vector3.up);

        // 梯形速度曲线：角差比例目标速度（末段按比例平滑减速）+ 速度上限 + 加速度斜坡
        float targetSpeed = Mathf.Clamp(angleError * pullGain, -pullMaxSpeed, pullMaxSpeed);
        pullSpeed = Mathf.MoveTowards(pullSpeed, targetSpeed, pullAccel * Time.deltaTime);
        pendingMode = CameraBrain.CameraMode.Regain;
        pendingYawWrite = CameraBrain.YawWrite.AddDelta;
        pendingYawValue = pullSpeed * Time.deltaTime;
        return true;
    }

    /// <summary>
    /// 玩家被遮挡判定：锁定的目标比玩家更靠近相机（投影深度更浅），且两者屏幕投影重叠
    /// （目标正压在玩家身上）→ 玩家被挡住、锁定无效：看得见锁定图标，看不见玩家。
    /// 典型场景：突刺/冲刺穿过 BOSS 后玩家落到 BOSS 身后，BOSS 挡在相机与玩家之间。
    /// 只用屏幕量判定（与设备分辨率无关），不在相机背后的一方交给出屏回拉处理。
    /// </summary>
    private bool IsTargetOccludingPlayer()
    {
        if (mainCam == null)
            mainCam = Camera.main;
        if (mainCam == null || playerTransform == null) return false;
        if (targetingSystem == null || !targetingSystem.HasTarget) return false;

        Vector3 targetPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        Vector3 playerChest = playerTransform.position + Vector3.up * playerChestHeight;

        // WorldToScreenPoint.z = 沿相机视线的深度（越小越靠近相机）
        Vector3 targetScreen = mainCam.WorldToScreenPoint(targetPos);
        Vector3 playerScreen = mainCam.WorldToScreenPoint(playerChest);
        // 任一方在相机背后：投影无定义（z<=0），交给出屏回拉/取景修正
        if (targetScreen.z <= 0f || playerScreen.z <= 0f) return false;

        // 目标必须明显比玩家更靠近相机——挡在玩家身前
        if (targetScreen.z > playerScreen.z - playerFrontDepthBias) return false;

        // 目标投影必须压住玩家（重叠）：目标只在侧边、没挡住玩家时不回正
        float dx = (targetScreen.x - playerScreen.x) / Screen.width * 2f;
        float dy = (targetScreen.y - playerScreen.y) / Screen.height * 2f;
        return dx * dx + dy * dy <= playerOccludeScreenRadius * playerOccludeScreenRadius;
    }

    /// <summary>
    /// 触发玩家被遮挡回正：目标角 = 相机绕到玩家背后（相机水平偏移方向 = 目标→玩家方向），
    /// 转到位后目标落在玩家身前、玩家在屏幕最前（不再被挡）。速度沿用原有回正口径
    /// （playerFrontRecoverSpeed，默认与 resetSpeed 同为 8）。
    /// 返回 true = 本帧起由回正接管（调用方跳过出屏回拉与取景修正）。
    /// </summary>
    private bool TryStartPlayerFrontRecover()
    {
        if (!IsTargetOccludingPlayer()) return false;

        // 手动优先：玩家正在转视角时让位（与取景修正同一口径；turnThreshold=999 时不抢）
        if (smoothedLook.magnitude > turnThreshold) return false;

        Vector3 targetPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        Vector3 away = Flatten(playerTransform.position - targetPos);
        if (away.sqrMagnitude < 0.0001f)
            away = Flatten(-playerTransform.forward); // 与目标几乎重叠：退化为玩家背后
        if (away.sqrMagnitude < 0.0001f) return false;

        // FreeLook 世界系轨道：相机水平偏移 = AngleAxis(m_XAxis, up) * back
        // → 令偏移方向 = away（远离目标、穿过玩家）即可让玩家夹在相机与目标之间
        playerFrontTargetX = Vector3.SignedAngle(Vector3.back, away.normalized, Vector3.up);
        playerFrontStartX = freeLook.m_XAxis.Value;
        playerFrontTimer = 0f;
        playerFrontRecovering = true;

        Debug.Log($"[PlayerFrontRecover] 玩家被锁定目标遮挡 → 快速回正 " +
                  $"startX={playerFrontStartX:F1} targetX={playerFrontTargetX:F1}");
        return true;
    }

    /// <summary>
    /// 玩家被遮挡回正进行中：按 playerFrontRecoverSpeed 线性插值把 m_XAxis 转到目标角
    /// （LerpAngle 走最短弧，跨越 ±180° 不会绕远路）。目标丢失/玩家接管视角时立即交还。
    /// 只修正水平（俯仰归玩家鼠标），与取景修正的"只做水平修正"口径一致。
    /// </summary>
    private void UpdatePlayerFrontRecover()
    {
        // 目标丢失/换目标：回正无意义，立即交还
        if (targetingSystem == null || !targetingSystem.HasTarget)
        {
            playerFrontRecovering = false;
            return;
        }

        // 手动优先：玩家转视角 → 放弃回正，并按取景修正口径挂起一小段
        if (smoothedLook.magnitude > turnThreshold)
        {
            playerFrontRecovering = false;
            manualOverride = true;
            manualOverrideUntil = Time.time + manualReleaseDelay;
            return;
        }

        playerFrontTimer += Time.deltaTime * playerFrontRecoverSpeed;
        float t = Mathf.Clamp01(playerFrontTimer);
        pendingMode = CameraBrain.CameraMode.Recover;
        pendingYawWrite = CameraBrain.YawWrite.SetAbsolute;
        pendingYawValue = Mathf.LerpAngle(playerFrontStartX, playerFrontTargetX, t);

        if (t >= 1f)
        {
            playerFrontRecovering = false;
            Debug.Log("[PlayerFrontRecover] 回正完成（玩家已回到屏幕最前）");
        }
    }

    private void GetMiddleButton()
    {
        // 首尾流程闸门：开始界面 / 结算界面不响应相机回正（否则 YOU DIED 时还能把镜头甩走）
        if (!GameFlowController.GameplayInputAllowed) return;
        if (Mouse.current?.middleButton.wasPressedThisFrame == true)
        {
            StartResetCamera();
        }
    }

    private void StartResetCamera()
    {
        var proxy = freeLook.Follow != null ? freeLook.Follow.GetComponent<CameraFollowProxy>() : null;
        if (proxy != null)
            proxy.SnapToPlayer();

        playerFrontRecovering = false; // 全量回正接管：撤销被遮挡回正，避免两套插值打架
        targetX = CalculateTargetX();
        isResetting = true;
        resetTimer = 0f;
        startX = freeLook.m_XAxis.Value;
        startY = freeLook.m_YAxis.Value;
    }

    private void UpdateResetCamera()
    {
        resetTimer += Time.deltaTime * resetSpeed;

        // S1：改由 CameraBrain 写轴。收尾帧只写一次——重构前先 Lerp 再 snap 会写两次，
        // 净效果相同，但会触发 CameraBrain 的单一写入者断言（见 CameraBrain.ApplyReset 注释）。
        if (resetTimer >= 1f)
        {
            isResetting = false;
            brain.ApplyReset(targetX, targetY);
        }
        else
        {
            brain.ApplyReset(Mathf.Lerp(startX, targetX, resetTimer),
                             Mathf.Lerp(startY, targetY, resetTimer));
        }
    }

    private void HandleCameraControl()
    {
        if (!isResetting)
        {
            // 鼠标输入由 CinemachineInputProvider 接管（legacy 轴名 + InputProvider 机制，
            // 项目 activeInputHandler=1 纯新 InputSystem，m_InputAxisValue 在此模式下无效）。
            // 这里只做两件事：
            // 1) 低通追踪 smoothedLook——供取景修正(ApplyFraming)判定"玩家正在转视角"
            // 2) 锁定钳制：锁定时 m_YAxis 钳在 [yMinLocked, yMaxLocked]（防贴地/万向锁）
            //    用低通值判定是否正在转视角，避免与 Cinemachine 内部每帧竞争。
            var lookDelta = lookAction.action.ReadValue<Vector2>();
            float alpha = 1f - Mathf.Exp(-lookSmooth * Time.deltaTime);
            smoothedLook = Vector2.Lerp(smoothedLook, lookDelta, alpha);

            bool turning = smoothedLook.sqrMagnitude > 0.0025f; // 阈值 0.05
            if (turning && brain != null)
                brain.ApplyTurnPitchClamp(yMinLocked, yMaxLocked);
        }
        else
        {
            UpdateResetCamera();
        }
    }

    public void ResetCamera()
    {
        StartResetCamera();
    }

    /// <summary>
    /// 调试用：当前平滑后的鼠标垂直输入（探针读取）。
    /// </summary>
    public float GetSmoothedLookY() => smoothedLook.y;

    /// <summary>
    /// 手动转视角是否正在让位取景（探针 manualYawActive 列）。
    /// 与取景修正的判定同口径：平滑后输入超过 turnThreshold，或已处于让位挂起期（manualOverride）。
    /// </summary>
    public bool ManualYawActive => smoothedLook.magnitude > turnThreshold || manualOverride;

    /// <summary>
    /// 探针 yawErrDeg：本帧「视线 → 目标」的水平方位角误差（度，±180 环绕；正 = 目标在视线右侧）。
    /// 任何模式下都有真值（几何量）；无目标时为 0。
    /// </summary>
    public float YawErrDeg => lastYawErrDeg;

    /// <summary>
    /// 探针 autoYawRateDeg：本帧实际生效的自动跟随偏航角速度（度/秒，带符号）。
    /// 死区内 / 手动让位中 / 本帧不是自动跟随时恒为 0——验收「让位期间 autoYawRate 归零」就看它。
    /// </summary>
    public float AutoYawRateDeg => lastAutoYawRateDeg;

    /// <summary>2026-10-12 构图诊断：当前方位角偏置（度）。负 = 相机往"把 BOSS 往右送"的方向偏。</summary>
    public float CompositionBiasDeg => compositionBiasDeg;
    /// <summary>2026-10-12 构图诊断：玩家胸口屏幕 X（NDC）。</summary>
    public float NdcPlayerX => lastNdcPlayerX;
    /// <summary>2026-10-12 构图诊断：锁定目标 LockPoint 屏幕 X（NDC）。</summary>
    public float NdcTargetX => lastNdcTargetX;

    // ---- 2026-10-14 构图环诊断（F8 探针新增列；纯只读，不改变任何相机行为）----
    /// <summary>构图积分项（度）：无扰锚定/积分上限/反饱和是否生效，看它就够。</summary>
    public float CompositionBiasIntegralDeg => compositionBiasIntegral;
    /// <summary>整形后的镜像参考值（NDC，= 构图环希望 BOSS 所在的屏 X）。</summary>
    public float CompositionRefTargetNdc => compositionTargetSmooth;
    /// <summary>出屏回拉（Regain）是否接管中。</summary>
    public bool IsPullActive => pulling;
    /// <summary>构图「出框让位」（compositionFrameGuardNdc）是否生效中。</summary>
    public bool IsCompositionGuardActive => compositionGuardActive;
    /// <summary>探针：本帧实测构图灵敏度 g = d(BOSS 屏 X)/d(yaw)（NDC/度）。</summary>
    public float CompositionGainNdcPerDeg => lastCompositionGain;
    /// <summary>探针：本帧构图解算误差（目标屏 X − 实际屏 X，NDC）。</summary>
    public float CompositionSolveErrNdc => lastSolveErr;

    /// <summary>
    /// S5 探针列 distTarget：本帧<b>期望距离</b>（米，相机↔玩家轨道半径，只可能 ≤ lockDistance）。
    /// 未起跳（策略从未跑过）时为 −1。与探针既有列 playerDist（实测深度）相减 = 几何挤压量。
    /// </summary>
    public float DesiredDistance => distanceInitialized ? desiredDistance : -1f;

    /// <summary>S5 诊断：本帧几何挤压是否命中（探针/脚本验证用，不进 CSV 列）。</summary>
    public bool SqueezeActive => squeezeActive;

    /// <summary>S5 诊断：最近一次几何挤压的允许距离（米；未命中 = −1）。</summary>
    public float LastSqueezeDistance => lastSqueezeDistance;

    /// <summary>S5 诊断：「目标过近」滞回闩锁当前是否吸合。</summary>
    public bool TargetTooCloseEngaged => targetTooCloseEngaged;

    /// <summary>
    /// S3 诊断：本帧「视线 → 目标」的竖直夹角（度，正 = 目标在视线上方；无目标/背后 = 0）。
    /// 与 <see cref="CameraBrain.PitchTarget"/> 一起可核对针孔恒等式 ndcY = tan(θ)/tan(FOV/2)。
    /// </summary>
    public float PitchErrDeg => lastPitchErrDeg;

    private float CalculateTargetX()
    {
        // 回正目标是"相机绕到玩家背后"。跟随点仍是玩家本体（Proxy 侧向分量为 0），
        // 所以这里继续用玩家 forward 即可；瞄准点的侧向偏移是取景偏置，不参与回正。
        var playerBackDirection = -playerTransform.forward;
        playerBackDirection.y = 0;
        playerBackDirection.Normalize();

        var cameraDirection = freeLook.transform.position - playerTransform.position;
        cameraDirection.y = 0;
        cameraDirection.Normalize();

        var deltaAngle = Vector3.SignedAngle(cameraDirection, playerBackDirection, Vector3.up);

        var tempAngle = freeLook.m_XAxis.Value + deltaAngle;

        while (tempAngle > 180) tempAngle -= 360;
        while (tempAngle < -180) tempAngle += 360;

        return tempAngle;
    }

    /// <summary>水平化（去掉 Y）：轨道角/方位角都只在 XZ 平面计算。</summary>
    private static Vector3 Flatten(Vector3 v) => new Vector3(v.x, 0f, v.z);

    /// <summary>
    /// 锁定目标锚点到玩家的水平距离（米），贴身追踪淡出（closeAssistNearDistance/FarDistance）用。
    /// 锚点口径与 yaw/取景/遮挡判定一致：<see cref="TargetingSystem.LockPoint"/>，回退 <c>CurrentTarget.position</c>。
    /// 无目标时返回 +∞ ⇒ 淡出量恒为 0（不会误放开阻尼）。
    /// </summary>
    private float TargetPlanarDistance()
    {
        if (playerTransform == null || targetingSystem == null || !targetingSystem.HasTarget) return float.PositiveInfinity;
        Vector3 anchor = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        return Flatten(anchor - playerTransform.position).magnitude;
    }

    /// <summary>
    /// 2026-10-12 构图（问题 1）：把「玩家屏幕 X ⇒ BOSS 应处的屏幕 X」的误差，慢速积分成
    /// 一个方位角偏置（<see cref="compositionBiasDeg"/>），叠加到自动跟随的目标方位角上。
    ///
    /// 为什么用外层反馈而不是直接套公式：偏置 → 屏幕 X 的灵敏度随距离/几何变化
    /// （<c>Probe/yawcal.csv</c> 实测 r=2.5m 时 d(BOSS 屏 X)/d(yaw) = −0.0077/deg），
    /// 闭环可以自适应任意距离，不需要按几何标定。
    ///
    /// 目标 = −镜像系数 × 玩家屏幕 X（默认完全对称：玩家 −0.15 ⇒ BOSS +0.15）。
    /// 玩家站在正中时目标也是 0 ⇒ 偏置自动回零，静止时 BOSS 回到画面中心。
    /// </summary>
    private void UpdateCompositionBias()
    {
        if (brain == null || !brain.EnableCompositionMirror)
        {
            // 关掉镜像时彻底清掉环内状态：否则再打开会带着上段残留的偏置/积分直接接管（阶跃甩镜头）。
            compositionBiasDeg = 0f;
            compositionBiasIntegral = 0f;
            compositionTargetSmooth = 0f;
            compositionRefInit = false;
            compositionReanchor = true;
            compositionGuardActive = false;
            return;
        }
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || targetingSystem == null || !targetingSystem.HasTarget) return;

        // ★ 2026-10-13 问题①终收口：攻击/卡肉期不冻结构图环，而是把 slew 按 yawResumeRamp 同步阻尼
        //   （攻击期低速率、解除后缓升）——偏置输出经阻尼 yaw 跟随生效，环保持认知、无解除追赶。
        // ★ 2026-10-12/13 闪避·攻击期间【钉住构图参考值】（不是冻结输出）：
        //   闪避是 0.5s 内的爆速位移、攻击是动画带着走的 root motion —— 两者都会让「镜像目标」被
        //   *非玩家意图* 的位移推动，外层构图环（P+I）追着跑就会**自激**：
        //   实测闪避时偏置 ±10° 振荡 + yaw 反向；**自动分诊实测空挥连段里关掉构图镜像一项就把
        //   jerk 砍掉 80%（1224→242）、机位速度峰值 114.8→30.6 m/s** —— 这就是「空挥相机晃动」的主因。
        //   做法：把参考值钉在上一帧值、环继续跟踪它（解除时无追赶爆发，见下方 desiredTargetX 处）。
        if (followProxy == null) followProxy = FindObjectOfType<CameraFollowProxy>();
        // 注：闪避期间不再"冻结输出后重锚"，改为下面的【冻结参考值】（环继续跟踪被钉住的目标 ⇒ 无解除爆发）。

        Vector3 targetPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;
        Vector3 playerPoint = playerTransform.position + Vector3.up * brain.CompositionPlayerHeight;
        Vector3 spPlayer = mainCam.WorldToScreenPoint(playerPoint);
        Vector3 spTarget = mainCam.WorldToScreenPoint(targetPos);
        if (spPlayer.z <= 0f || spTarget.z <= 0f) return; // 任一点在相机背后：投影无定义，本帧不动偏置

        float ndcPlayerX = (spPlayer.x / Screen.width) * 2f - 1f;
        float ndcTargetX = (spTarget.x / Screen.width) * 2f - 1f;
        lastNdcPlayerX = ndcPlayerX;
        lastNdcTargetX = ndcTargetX;

        // ★ 2026-10-14 无扰切换（问题①：斜向靠近首次自动锁定时的巨幅晃动）
        //   换目标 / 从非取景态重新进入时，把参考值【锚在当前 BOSS 屏 X】上 ⇒ 起始误差 = 0。
        //   旧实现参考值直接跳到镜像目标（−玩家屏 X），锁上瞬间误差可达 ±0.5 NDC ⇒ 比例项一步给
        //   ±60°（夹到 compositionMaxBiasDeg=45°）⇒ 相机瞬甩 + 环内过冲（确定性装置实测：
        //   BOSS 屏 X 一次扫过 1.13 NDC、自动偏航 13 次换向、|角速度| P90 163°/s）。
        //   锚定后构图只修正「锁定之后的变化」，不再对锁定瞬间的既有偏差做阶跃响应。
        if (compositionReanchor || targetingSystem.CurrentTarget != lastCompositionTarget)
        {
            compositionReanchor = false;
            compositionGuardActive = false;
            lastCompositionTarget = targetingSystem.CurrentTarget;
            compositionRefInit = false;   // ⇒ 下一段把参考锚在当帧 ndcTargetX
            compositionBiasIntegral = 0f;
            compositionBiasDeg = 0f;
            lastCompErr = 0f;
        }

        // ★ 2026-10-14 出框让位（问题②：BOSS 被构图环顶到画面边界后来回弹）
        //   |BOSS 屏 X| 超过 compositionFrameGuardNdc ⇒ 构图环停止推（偏置/积分按各自速率退回 0），
        //   把 BOSS 交还给「方位角自动跟随」拉回画面；回到滞回带内侧再重新锚定接管（无扰）。
        //   构图环的职责只是「把 BOSS 放到镜像位」——一旦 BOSS 已经出框，继续推就是和自动跟随对拉，
        //   必然形成「推到边界 → 弹回 → 再推」的极限环（用户报的问题 2）。
        float frameGuard = brain.CompositionFrameGuardNdc;
        bool guardNow = frameGuard > 0.0001f && Mathf.Abs(ndcTargetX) > frameGuard;
        if (compositionGuardActive)
        {
            if (!guardNow && Mathf.Abs(ndcTargetX) <= frameGuard * 0.9f) compositionGuardActive = false;
        }
        else if (guardNow)
        {
            compositionGuardActive = true;
        }

        if (compositionGuardActive)
        {
            compositionBiasIntegral = Mathf.MoveTowards(
                compositionBiasIntegral, 0f, brain.CompositionBiasRate * Time.deltaTime);
            float guardSlew = brain.CompositionBiasSlewRate * Mathf.Lerp(attackYawRateScale, 1f, yawResumeRamp);
            compositionBiasDeg = guardSlew > 0.0001f
                ? Mathf.MoveTowards(compositionBiasDeg, 0f, guardSlew * Time.deltaTime)
                : 0f;
            compositionRefInit = false; // 退出让位后重新锚定（无扰接管）
            return;
        }

        float maxTarget = Mathf.Max(0f, brain.CompositionMaxTargetNdc);

        // ================================================================================
        //  ★ 2026-10-14 增益归一化解算（默认路径；替代旧的 P+I 屏幕位置反馈）
        //
        //  为什么必须换（用户 F8 实测证据）：屏幕 X 对 yaw 的灵敏度 g 随距离变化约 20 倍
        //    （相机轨道 R=5.2m：BOSS 5m 处 g≈0.001、10m≈0.0114、20m≈0.0175 NDC/度）。
        //    固定 P=60 ⇒ 闭环增益 = 60·g = 0.06(近) ~ 1.05(远)：远处自激、近处跟不动，
        //    「离 BOSS 越远抖得越明显」就是这条曲线。
        //  做法：逐帧实测 g（把相机位姿与瞄准点绕跟随基准点虚拟旋转 ±ε 度重新投影 BOSS，
        //   中心差分；不动真相机），再解出「要挪 err 个 NDC 需要多少度偏置」= err/g，
        //   乘 compositionSolveGain(<1) 后按 slew 逼近 ⇒ 闭环增益与几何无关、必过阻尼。
        // ================================================================================
        if (brain.CompositionUseNormalizedSolve)
        {
            float desiredX = Mathf.Clamp(-ndcPlayerX * brain.CompositionMirrorGain, -maxTarget, maxTarget);
            // 攻击/闪避期钉住目标（与旧路径同口径：位移由动画带着走，不该驱动构图）
            if (followProxy != null && (followProxy.IsPlayerDodging || followProxy.IsPlayerAttacking
                || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen)))
                desiredX = compositionTargetSmooth;
            compositionTargetSmooth = desiredX; // 仅作诊断/下一步冻结基准（解算路径不追参考值）

            float errSolve = desiredX - ndcTargetX;
            lastSolveErr = errSolve;
            float errSolveEff = Mathf.Sign(errSolve) * Mathf.Max(0f, Mathf.Abs(errSolve) - brain.CompositionDeadzoneNdc);

            float tanHalfFovH = Mathf.Tan(mainCam.fieldOfView * 0.5f * Mathf.Deg2Rad) * Mathf.Max(mainCam.aspect, 0.01f);
            float g = EstimateTargetNdcPerYawDeg(targetPos, tanHalfFovH);
            lastCompositionGain = g;

            float wanted;
            if (Mathf.Abs(g) < compositionGainFloor)
            {
                // 几何退化（g→0：BOSS 恰好落在轨道半径附近，转相机几乎不改变它的屏 X）
                // ⇒ 镜像目标用 yaw 根本不可达，别去顶（旧 P+I 会一路积分到 45° 上限卡死）。
                wanted = 0f;
            }
            else
            {
                float solveVal = errSolveEff / g * brain.CompositionSolveGain;
                // ★ 2026-10-14 内环死区补偿：内环在 |总误差| < autoDeadzone 时停转 ⇒ 「解算偏置」若小于该死区
                //   就被整个吞掉（用户 F8 实测：解算 −3.1° vs 死区 3° ⇒ 镜像达成度 93%→9%）。
                //   在解算方向上再压一个死区量；按 |误差| 淡入保证误差过零时连续、不抖。
                float dz = (brain != null ? brain.AutoDeadzone : 0f) * brain.CompositionDeadzoneCompScale;
                float comp = 0f;
                if (dz > 0.0001f && Mathf.Abs(solveVal) > 1e-3f)
                {
                    float fade = brain.CompositionDeadzoneCompFadeNdc;
                    float wgt = fade > 1e-4f ? Mathf.Clamp01(Mathf.Abs(errSolveEff) / fade) : 1f;
                    comp = Mathf.Sign(solveVal) * dz * wgt;
                }
                wanted = Mathf.Clamp(solveVal + comp,
                                     -brain.CompositionMaxBiasDeg, brain.CompositionMaxBiasDeg);
                // 防止解算结果单帧跳变：按 slew 逼近（与旧路径同一限速）
                float sl = brain.CompositionBiasSlewRate * Mathf.Lerp(attackYawRateScale, 1f, yawResumeRamp);
                if (sl > 0.0001f)
                    wanted = Mathf.MoveTowards(compositionBiasDeg, wanted, sl * Time.deltaTime);
            }
            compositionBiasDeg = Mathf.Clamp(wanted, -Mathf.Max(1f, brain.CompositionMaxBiasDeg),
                                             Mathf.Max(1f, brain.CompositionMaxBiasDeg));
            return;
        }

        float desiredTargetX = Mathf.Clamp(-ndcPlayerX * brain.CompositionMirrorGain, -maxTarget, maxTarget);

        // ★ 2026-10-12 参考值整形（阶跃 → 斜坡）：玩家从侧移切到前后跑时镜像目标会阶跃回 0，
        //   构图环（P+I）对阶跃欠阻尼 ⇒ 实测相机 yaw ±2° 衰减振荡 1.5s（用户报的"回中心后晃两下"）。
        //   整形后过冲消失，方向反转仍是斜坡（~0.2s 建立）→ 整体反转仍 ~0.4s 完成。
        // ★ 2026-10-13 闪避期间冻结【参考值】：把目标钉在上一帧整形后的值，构图环继续正常跟踪它。
        //   旧做法是"冻结输出 + 解除后重锚"，F8 实测闪避后 yaw 仍以 τ≈0.25s 衰减 0.5~0.7s（用户体感=惯性），
        //   根源就是冻结期间参考值一直在变、解除瞬间环要去追。钉住参考值后解除即连续，无追赶。
        if (followProxy != null && (followProxy.IsPlayerDodging || followProxy.IsPlayerAttacking
            || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen)))
            desiredTargetX = compositionTargetSmooth;

        // ★ 2026-10-14 无扰锚点：初值取【当帧 BOSS 屏 X】而不是镜像目标 —— 换目标后的第一帧误差为 0。
        if (!compositionRefInit) { compositionTargetSmooth = ndcTargetX; compositionRefInit = true; }

        // 参考值整形：一阶（τ）+ 速率上限（compositionTargetSlewRate）双重防阶跃。
        // 速率上限是 2026-10-14 新增：τ 整形在 0.15s 内完成的阶跃面前等于没整形（等效 1.0 NDC/s 的斜坡
        // 仍会激励 P+I 欠阻尼），限速后参考值一定是有界斜坡 ⇒ 一阶被控对象无过冲。
        {
            float next = compositionTargetSmooth;
            float refTau = brain.CompositionRefTau;
            if (refTau > 0.0001f)
                next = Mathf.Lerp(next, desiredTargetX, 1f - Mathf.Exp(-Time.deltaTime / refTau));
            else
                next = desiredTargetX;
            float refSlew = brain.CompositionTargetSlewRate;
            if (refSlew > 0.0001f)
                next = Mathf.MoveTowards(compositionTargetSmooth, next, refSlew * Time.deltaTime);
            compositionTargetSmooth = next;
        }

        float err = compositionTargetSmooth - ndcTargetX; // >0 = BOSS 还不够靠右
        // 死区用"软削减"而不是直接 return：否则跨死区边界时比例项会跳变。
        float errEff = Mathf.Sign(err) * Mathf.Max(0f, Mathf.Abs(err) - brain.CompositionDeadzoneNdc);

        // 符号：m_XAxis 增大（相机方位角增大）⇒ BOSS 屏 X 减小（实测 d/dyaw < 0）
        // ⇒ 想让 BOSS 往右（err > 0）就得让偏置往负走。
        float maxBias = Mathf.Max(1f, brain.CompositionMaxBiasDeg);

        // ★ 2026-10-12：P + I 双项。
        //   纯积分的问题（用户报："玩家从左切到右后 BOSS 还在右侧，几秒后才恢复"）：
        //   方向反转时偏置要从 −26° 走到 +26°，按 60°/s·NDC 的积分速率要 ≈2.4s 才走完。
        //   比例项按当前误差立刻给出偏置（闭环增益实测 ≈0.64，不过冲）⇒ 反转后 ~0.3s 内大部分误差就纠正，
        //   积分项只负责把残余的模型误差慢慢磨平。
        // ★ 2026-10-12 反向去饱和：误差符号翻转（玩家从左跑切到右跑）时把历史积分按比例缩小。
        //   否则上一方向积累的积分会把比例项的快响应直接抵消（实测：反转瞬间 pTerm 已有 +20°，
        //   但旧积分 −23° 把它吃掉，bias 仍要从 −24° 慢慢爬 ⇒ 用户看到的"几秒后才恢复构图"）。
        //   注意：只在【显著误差】(> compositionReverseResetBand) 换向时才触发——
        //   否则稳态时 errEff 在 0 附近抖动会反复触发，把积分一次次打回 0（实测构图退化成锯齿）。
        if (Mathf.Abs(errEff) > compositionReverseResetBand && lastCompErr != 0f
            && Mathf.Sign(errEff) != Mathf.Sign(lastCompErr))
        {
            compositionBiasIntegral *= 0.25f;
        }
        if (Mathf.Abs(errEff) > compositionReverseResetBand) lastCompErr = errEff;

        // ★ 2026-10-14 积分上限 + 反积分饱和：
        //   ① 积分单独夹在 compositionMaxIntegralDeg —— 几何退化（BOSS 贴脸、转相机几乎不改变它屏 X）时
        //      误差永远磨不平，旧实现积分会一路涨到 45° 上限并把镜头顶死在歪角（实测 0.6° → 36.3° 单调爬升）；
        //   ② 比例项单独就顶到偏置上限时冻结积分（并把已有积分退回 0）—— 否则饱和期间积分继续累积，
        //      误差反号后要等积分慢慢退回来，表现为「推到边界 → 停一会 → 再弹回」。
        float pTerm = -brain.CompositionProportionalGain * errEff;
        float maxIntegral = Mathf.Clamp(brain.CompositionMaxIntegralDeg, 0f, maxBias);
        bool integrateAllowed = maxIntegral > 0.0001f && Mathf.Abs(pTerm) < maxBias - 0.01f;
        if (integrateAllowed)
            compositionBiasIntegral = Mathf.Clamp(
                compositionBiasIntegral - brain.CompositionBiasRate * errEff * Time.deltaTime, -maxIntegral, maxIntegral);
        else
            compositionBiasIntegral = Mathf.MoveTowards(
                compositionBiasIntegral, 0f, brain.CompositionBiasRate * Time.deltaTime);
        float wantedBias = Mathf.Clamp(pTerm + compositionBiasIntegral, -maxBias, maxBias);

        // ★ 2026-10-12 偏置变化速率限幅：把"期望偏置的跳变"（比例项 + 去饱和 ×0.25）变成有界斜坡。
        //   实测不限制时：侧移→后退的去饱和瞬间期望偏置跳 +23°，一阶被控对象被阶跃激励 →
        //   相机 yaw ±2° 衰减振荡 1.5s（用户报的"回中心后晃两下"）。斜坡输入则无过冲。
        float slew = brain.CompositionBiasSlewRate * Mathf.Lerp(attackYawRateScale, 1f, yawResumeRamp);
        if (slew > 0.0001f)
            compositionBiasDeg = Mathf.MoveTowards(compositionBiasDeg, wantedBias, slew * Time.deltaTime);
        else
            compositionBiasDeg = wantedBias;
    }

    /// <summary>
    /// 本帧「BOSS 屏 X 对 yaw 的局部灵敏度」g = d(ndcX)/d(yaw)（NDC/度），中心差分实测（不动真相机）。
    ///
    /// 做法：把相机位姿与瞄准点绕**跟随基准点**（Proxy 的 XZ）水平旋转 ±ε 度，用与
    /// <see cref="UpdateCompositionBias"/> 同一套投影口径重新算 BOSS 屏 X，取中心差分。
    /// 只做水平：与实际 yaw 轴（绕 up）一致。
    ///
    /// 为什么需要它：该灵敏度随几何变化约 20 倍（R=5.2m 时 BOSS 5m ≈0.001、20m ≈0.0175 NDC/度），
    /// 固定比例增益必然「近处跟不动、远处自激」——「离 BOSS 越远抖得越明显」就是这个曲线。
    /// 有了 g，外环闭环增益 = compositionSolveGain（常数、与距离无关）。
    /// </summary>
    private float EstimateTargetNdcPerYawDeg(Vector3 targetPos, float tangentHalfFovH)
    {
        if (mainCam == null || playerTransform == null || tangentHalfFovH < 1e-5f) return 0f;

        const float eps = 2f; // 度
        Vector3 camPos = mainCam.transform.position;
        Vector3 follow = followProxy != null ? followProxy.SmoothedBaseXZ : playerTransform.position;
        follow.y = camPos.y;
        Vector3 rel = camPos - follow; rel.y = 0f;

        Vector3 playerBase = playerTransform.position + Vector3.up * brain.CompositionPlayerHeight;
        Vector3 aimNow = aimTarget != null ? aimTarget.AimPosition : playerBase;
        Vector3 aimRel = aimNow - playerBase; aimRel.y = 0f;

        float ndcPrev = 0f, ndcNext = 0f;
        for (int i = 0; i < 2; i++)
        {
            float d = (i == 0) ? -eps : eps;
            Quaternion rot = Quaternion.AngleAxis(d, Vector3.up);
            Vector3 camEps = follow + (rot * rel);
            camEps.y = camPos.y;
            Vector3 aimEps = playerBase + (rot * aimRel);

            Vector3 fwd = Flatten(aimEps - camEps);
            Vector3 to = Flatten(targetPos - camEps);
            if (fwd.sqrMagnitude < 1e-6f || to.sqrMagnitude < 1e-6f) return 0f;
            fwd.Normalize();
            // ndcX 与 SignedAngle(fwd,to,up) 同号（right = up × fwd）；|夹角|>60° 时 tan 发散，夹住
            float ang = Mathf.Clamp(Vector3.SignedAngle(fwd, to, Vector3.up), -60f, 60f);
            float ndc = Mathf.Tan(ang * Mathf.Deg2Rad) / tangentHalfFovH;
            if (i == 0) ndcPrev = ndc; else ndcNext = ndc;
        }
        return (ndcNext - ndcPrev) / (2f * eps);
    }

    /// <summary>
    /// 本帧「相机视线 → 目标」的水平方位角误差（度，±180° 环绕空间；正 = 目标在视线右侧/顺时针侧，
    /// 与 m_XAxis 增量同号——出屏回拉与自动跟随共用这一个符号约定）。
    /// 无目标 / 退化几何（相机与目标水平重合）返回 0。
    /// 探针 yawErrDeg 与自动跟随算法读的是同一个值，避免"探头看到的"和"控制器用的"不一致。
    /// </summary>
    private float ComputeYawErrDeg()
    {
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || targetingSystem == null || !targetingSystem.HasTarget) return 0f;

        Vector3 enemyPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;

        // ★ 2026-10-12 修复「锁定后左右晃动」第 2 半：误差源可切换（见 CameraBrain.yawErrorSource）。
        // PlayerAzimuth（默认）：误差 = 「相机绕玩家的方位角」→「玩家背对目标的方向」。
        //   被控对象增益恒为 1（转轴 1° = 误差减 1°），与距离/几何无关 ⇒ 不会自激、不需要按几何调增益。
        //   符号与 CalculateTargetX()（中键回正）逐字同源：m_XAxis.Value + 本误差 = 目标轴值。
        if (brain != null && brain.YawErrorSourceMode == CameraBrain.YawErrorSource.PlayerAzimuth)
        {
            Vector3 orbitDir = Flatten(mainCam.transform.position - playerTransform.position);
            Vector3 targetDir = Flatten(enemyPos - playerTransform.position);
            if (orbitDir.sqrMagnitude < 1e-4f || targetDir.sqrMagnitude < 1e-4f) return 0f;
            // + compositionBiasDeg：把"目标方位角"整体偏置，即"相机多转/少转一点"。
            // 标定实测（Probe/yawcal.csv，r=2.5m）：m_XAxis +8° ⇒ BOSS 屏 X −0.061，而玩家屏 X 完全不变
            // ⇒ 该偏置只挪 BOSS，正好用于镜像构图（见 CameraBrain.enableCompositionMirror）。
            return Vector3.SignedAngle(orbitDir.normalized, -targetDir.normalized, Vector3.up) + compositionBiasDeg;
        }

        // CameraBearing：母本 §四 S2 原文口径（相机视线 → 目标）。被控对象增益随几何变号，保留做对照。
        Vector3 camFwd = mainCam.transform.forward; camFwd.y = 0f;
        Vector3 toTarget = enemyPos - mainCam.transform.position; toTarget.y = 0f;
        if (camFwd.sqrMagnitude < 1e-6f || toTarget.sqrMagnitude < 1e-6f) return 0f;
        return Vector3.SignedAngle(camFwd.normalized, toTarget.normalized, Vector3.up);
    }

    /// <summary>
    /// 本帧「相机视线 → 目标点」的竖直夹角（度，正 = 目标在视线上方），S3 自动 pitch 的输入量。
    /// 用相机局部坐标（<c>Atan2(local.y, local.z)</c>）而不是 <c>SignedAngle(camFwd, toTarget, camRight)</c>：
    /// 前者与探针的 ndcY 满足同一个针孔恒等式（tan 比值），后者在相机有 roll 时不是同一个平面角。
    /// <paramref name="inFront"/> = 目标是否在相机前方（local.z &gt; 0）；背后时夹角无定义，返回 0。
    /// 目标点口径与 yaw / 取景 / 遮挡判定一致：<see cref="TargetingSystem.LockPoint"/>，
    /// 回退 <c>CurrentTarget.position</c>。
    /// </summary>
    private float ComputePitchErrDeg(out bool inFront)
    {
        inFront = false;
        if (mainCam == null) mainCam = Camera.main;
        if (mainCam == null || targetingSystem == null || !targetingSystem.HasTarget) return 0f;

        Vector3 targetPos = targetingSystem.LockPoint != null
            ? targetingSystem.LockPoint.position
            : targetingSystem.CurrentTarget.position;

        Vector3 local = mainCam.transform.InverseTransformPoint(targetPos);
        if (local.z <= 0.01f) return 0f;   // 背后半球：竖直夹角无定义（投影发散）
        inFront = true;
        return Mathf.Atan2(local.y, local.z) * Mathf.Rad2Deg;
    }

#if UNITY_EDITOR
    /// <summary>
    /// 调试框：Game 视图屏幕中心画锁定范围矩形。
    /// 红框 = 硬钳制实际生效范围（clampWidth/Height）；
    /// 绿框 = 观察框（debugFrameWidth/Height，手动调参数规划范围）。
    /// 仅编辑器 Play 模式显示。
    /// </summary>
    private void OnGUI()
    {
        if (!showDebugFrame || !Application.isPlaying) return;

        float cx = Screen.width / 2f;
        float cy = Screen.height / 2f;
        float halfW = Screen.width / 2f;
        float halfH = Screen.height / 2f;

        // 红框：实际生效的钳制范围
        drawRectOutline(cx, cy, clampWidth * halfW, clampHeight * halfH, new Color(1f, 0.25f, 0.2f, 0.85f));
        // 绿框：观察/规划用
        drawRectOutline(cx, cy, debugFrameWidth * halfW, debugFrameHeight * halfH, new Color(0.3f, 1f, 0.4f, 0.85f));
        // 中心十字
        drawRectFilled(cx - 1, cy - 10, 2, 20, new Color(1f, 1f, 1f, 0.6f));
        drawRectFilled(cx - 10, cy - 1, 20, 2, new Color(1f, 1f, 1f, 0.6f));
    }

    private static Texture2D whiteTex;
    private static Texture2D WhiteTex
    {
        get
        {
            if (whiteTex == null)
            {
                whiteTex = new Texture2D(1, 1);
                whiteTex.SetPixel(0, 0, Color.white);
                whiteTex.Apply();
            }
            return whiteTex;
        }
    }

    private static void drawRectOutline(float cx, float cy, float halfW, float halfH, Color color)
    {
        drawRectFilled(cx - halfW, cy - halfH, halfW * 2f, 2f, color);          // 上
        drawRectFilled(cx - halfW, cy + halfH - 2f, halfW * 2f, 2f, color);     // 下
        drawRectFilled(cx - halfW, cy - halfH, 2f, halfH * 2f, color);          // 左
        drawRectFilled(cx + halfW - 2f, cy - halfH, 2f, halfH * 2f, color);     // 右
    }

    private static void drawRectFilled(float x, float y, float w, float h, Color color)
    {
        var prevColor = GUI.color;
        GUI.color = color;
        GUI.DrawTexture(new Rect(x, y, w, h), WhiteTex);
        GUI.color = prevColor;
    }
#endif
}
