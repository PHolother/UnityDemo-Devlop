using Cinemachine;
using UnityEngine;

/// <summary>
/// 相机取景大脑（S1）—— 全工程唯一的 <c>freeLook.m_XAxis.Value</c> / <c>m_YAxis.Value</c> 写入者。
///
/// 【为什么需要它】
/// 重构前 <see cref="PlayerCameraReset"/> 用 if-else 串联 4 套取景接管，每套各自直接写
/// m_XAxis.Value（共 5 处：投影 P 控制 / 出屏回拉 / 玩家被遮挡回正 / 中键重置 / ……），
/// 靠先后顺序仲裁，没有模式标签、没有滞回、没有最短停留，探针也无法区分「相机为什么在转」。
/// 重构后 <see cref="PlayerCameraReset"/> 只产出「意图」（FrameIntent），本组件负责：
///   1) 模式机：CameraMode + enterTime + minDwellTime 仲裁，一帧只有一个模式生效、不叠加；
///   2) 唯一写入点：鼠标 AxisState 更新完成后，由这里统一 apply（含 Update 相位的重置 / 俯仰钳制）；
///   3) 回归守卫：一帧内 m_XAxis.Value 被模式写入两次即 LogError。
///
/// 【执行顺序】<c>[DefaultExecutionOrder(10000)]</c> —— 晚于 CinemachineBrain（默认 0）的 LateUpdate，
/// 保证「鼠标输入先更新 → 再被本组件统一覆盖」成立。<see cref="PlayerCameraReset"/>（默认 0）
/// 先提交本帧意图，本组件在其后的 LateUpdate 里 apply。S1 明确该顺序并用 F7 基线数据验证。
///
/// 【S1 边界】只做骨架与行为等价：<c>minDwellTime</c> 固定 0（立即切换）；Special 恒不进入（桩）。
///
/// 【S2 边界】启用 yaw 自动跟随所需的三个参数（<see cref="autoDeadzone"/> /
/// <see cref="maxAutoYawRate"/> / <see cref="autoYawLagTau"/>）+ 把 <c>minDwellTime</c> 从 0 提到
/// 占位表值 0.15；算法写在 <see cref="PlayerCameraReset"/> 的取景分支里，本组件只提供参数与统一 apply。
///
/// 【S3 边界（本次）】<b>pitch 独立化</b>：锁定态（Lock/Acquire）由「目标点相对相机的竖直夹角」驱动
/// 俯仰轴（<see cref="pitchFollowGain"/>），命令夹在 <see cref="pitchMin"/> / <see cref="pitchMax"/> 内；
/// 自由态不自动驱动俯仰（只保留 ApplyYawClamp 的钳制语义）；鼠标 Y 输入超过阈值时暂停自动 pitch
/// （与 yaw 同一套 manualOverride / manualReleaseDelay 语义）。算法在
/// <see cref="PlayerCameraReset"/> 的 ApplyPitchFollow 里，本组件负责在 apply 时刻夹取 + 供探针读 pitchTarget。
/// 仍未实现、等后续 S 的占位参数：special*（Special 模式无行为规格，保持 S1 的桩）、
/// regain* / lockDistance / lostTarget* / acquireCooldown。
/// 取值决策见交接文档 §5/§6：**本组件里所有数值都是占位值，未经实测调优，不要顺手改**。
/// </summary>
[DefaultExecutionOrder(10000)]
public class CameraBrain : MonoBehaviour
{
    /// <summary>取景模式。优先级：Special &gt; Recover &gt; Regain &gt; Lock/Acquire &gt; Free。</summary>
    public enum CameraMode
    {
        /// <summary>无目标 / 取景关闭 / 被 3C 测试台压制：不接管。</summary>
        Free,
        /// <summary>刚获得目标、过渡窗口内。S1 算法与 Lock 完全相同，只作阶段标签。</summary>
        Acquire,
        /// <summary>锁定取景：屏幕投影 P 控制。</summary>
        Lock,
        /// <summary>玩家被锁定目标遮挡：绕到玩家背后。</summary>
        Recover,
        /// <summary>目标投影出屏：方位角直达回拉。</summary>
        Regain,
        /// <summary>玩家高速位移。S1 固定判定为 false（桩），S2 启用。</summary>
        Special
    }

    /// <summary>本帧对 m_XAxis.Value 的写入方式。</summary>
    public enum YawWrite
    {
        /// <summary>本帧不写 yaw（例：刚触发回正、手动让位挂起中、死区内）。</summary>
        None,
        /// <summary>相对写入：Value += yawValue（现状 ApplyFraming / TryOffscreenPull 语义）。</summary>
        AddDelta,
        /// <summary>绝对写入：Value = yawValue（现状 UpdatePlayerFrontRecover / 中键重置语义）。</summary>
        SetAbsolute
    }

    /// <summary>
    /// <see cref="PlayerCameraReset"/> 每帧产出的「意图」：谁想接管 + 本帧 yaw 建议值 + 俯仰钳制请求。
    /// 纯数据，不含任何算法——算法仍在 PlayerCameraReset 里逐字保留。
    /// </summary>
    public struct FrameIntent
    {
        public CameraMode desiredMode;
        public YawWrite yawWrite;
        public float yawValue;
        /// <summary>是否请求 ApplyYawClamp 语义（仅锁定取景路径发出）。</summary>
        public bool hasPitchLockClamp;
        public float pitchLockMin;

        /// <summary>
        /// S3：本帧是否由「自动 pitch」驱动俯仰（锁定态 Lock/Acquire 才为 true）。
        /// 为 true 时 CameraBrain 把 <see cref="pitchDelta"/> 加在当前 Y 上并夹进
        /// [pitchMin, pitchMax]，结果就是探针列 pitchTarget；为 false 时不碰 Y（自由态语义）。
        /// </summary>
        public bool hasPitchFollow;
        /// <summary>S3：本帧俯仰轴增量（加在「鼠标 AxisState 更新后的当前值」上；负 = 往下压）。</summary>
        public float pitchDelta;

        /// <summary>
        /// S5：本帧是否给出【期望距离】。<see cref="PlayerCameraReset"/> 的距离策略每帧都给
        /// （距离不属于「三套取景接管」，被 3C 测试台压制时照样生效）。
        /// </summary>
        public bool hasDistanceCommand;
        /// <summary>
        /// S5：本帧期望距离（米，相机↔玩家轨道半径）。只可能 ≤ lockDistance——母本 §四 S5 明确
        /// 不为了「敌人出框」拉远；只有几何挤压与「目标过近」两条例外允许推近。
        /// 由本组件写到 FreeLook MiddleRig 的 m_Radius（唯一写入者）。
        /// </summary>
        public float desiredDistance;

        /// <summary>本帧不接管、不写轴。</summary>
        public static FrameIntent Free => new FrameIntent
        {
            desiredMode = CameraMode.Free,
            yawWrite = YawWrite.None
        };
    }

    [Header("模式仲裁")]
    [Tooltip("模式切换最短停留（秒）。S1 行为等价阶段是 0（立即切换）；S2 起用占位表值 0.15（凭空占位）。\n" +
             "注意：它只延迟 camMode 这个【标签】的切换，不改变谁在写 yaw——yaw 所有权仍由 " +
             "PlayerCameraReset 的分支当场决定，所以标签可能比实际算法晚 0~0.15s")]
    [SerializeField] private float minDwellTime = 0.15f;

    // ==================================================================================
    //  S2：yaw 自动跟随参数（母本 §五 占位表，照抄，未调优）
    //  算法在 PlayerCameraReset.ApplyFraming；这里只承载数值，供 Inspector/场景调参。
    // ==================================================================================

    [Header("yaw 自动跟随（S2 占位值）")]
    [Tooltip("自动跟随死区（单位：方位角误差【度】）：|e| 小于此值 → 本帧自动跟随增量 = 0。\n" +
             "⚠ 母本把它注成「等效现值 clampWidth」，那个等价性不成立：clampWidth 是屏幕 NDC（场景里 0.75），\n" +
             "这里是与设备无关的方位角（度），量纲不同。0.25° 极小 ⇒ 实际效果是「把敌人钉在屏幕中心附近」，\n" +
             "而不是母本 §八.2 想要的「保持在死区内即可」。要变成后者得取「clampWidth 对应的方位角」\n" +
             "（16:9 / FOV45 下 0.75 NDC ≈ 28.9°）——那是手感决策，母本 §六 明确延后，这里不擅自改。")]
    [SerializeField] private float autoDeadzone = 0.25f;

    [Tooltip("自动跟随最大角速度（度/秒）：单帧增量上限 = 该值 × dt。占位值 200（平稳段偏航角速度实测 P95 = 194）")]
    [SerializeField] private float maxAutoYawRate = 200f;

    [Tooltip("自动跟随方位角误差的一阶低通时间常数（秒，凭空占位）。误差先滞后、再算增量；≤0 表示不滞后")]
    [SerializeField] private float autoYawLagTau = 0.12f;

    [Tooltip("yaw 自动跟随【比例增益】（单位 1/秒）：角速度 = 该增益 × 方位角误差(度) → 度/秒，\n" +
             "再夹到 maxAutoYawRate，本帧增量 = 角速度 × dt（与帧率无关）。\n" +
             "★ 2026-10-12 修复「锁定后视角左右晃动」时新增：原实现把误差当成【本帧增量】用\n" +
             "（隐含增益 1/dt = 60~300/s，误差一超过 maxRate*dt 就饱和 200°/s）⇒ 继电器极限环。\n" +
             "闭环时间常数 ≈ 1/(增益 × 被控对象增益)，本项目被控对象增益 ≈ 0.15~0.25（相机绕玩家转 1°\n" +
             "只改变目标方位角 0.15~0.25°），所以 12/s 对应时间常数 ≈ 0.4~0.6s。\n" +
             "调大 = 跟得紧但容易过冲/摆动；调小 = 稳但滞后（实测扫描见 Probe/yawfix.csv）。\n" +
             "【在哪里配置】Player Camara 上的 CameraBrain；改完 Ctrl+S 存场景")]
    [SerializeField] private float yawFollowGain = 12f;

    /// <summary>自动跟随的误差源（见 <see cref="yawErrorSource"/>）。</summary>
    public enum YawErrorSource
    {
        /// <summary>母本 §四 S2 原文：相机视线 → 目标 的方位角差（SignedAngle(camFwd, toTarget)）。</summary>
        CameraBearing = 0,
        /// <summary>玩家 → 目标 的方位角反方向（相机停在「玩家背对目标」处）——被控对象增益恒为 1。</summary>
        PlayerAzimuth = 1,
    }

    [Tooltip("yaw 自动跟随【误差源】\n" +
             "• PlayerAzimuth（默认，2026-10-12 修复后）：误差 = 相机绕玩家的方位角 → 「玩家背对目标」的方位角。\n" +
             "  被控对象增益恒等于 1（转轴 1° = 误差减 1°），与距离/几何无关 ⇒ 任何距离都收敛、不会自激。\n" +
             "• CameraBearing：误差 = 相机视线 → 目标的水平夹角（母本 §四 S2 原文）。\n" +
             "  被控对象增益 = r(R·cosφ − r)/d²，随几何在 +0.5 ~ −2 之间变号，且在「目标在玩家与相机之间」\n" +
             "  （r < R·cosφ）时【变正 = 正反馈】⇒ 相机会绕圈找不着目标（实测该几何下误差停在 20°、\n" +
             "  相机一次转 130°）。这就是实战「锁定后左右晃动」的第二半根因，故默认改用 PlayerAzimuth。\n" +
             "两者稳态等价：目标都在画面水平中心（r = 0.15~0.25 时只差视差量级的几度）。")]
    [SerializeField] private YawErrorSource yawErrorSource = YawErrorSource.PlayerAzimuth;

    // ==================================================================================
    //  2026-10-12 构图修复（问题 1）：玩家侧移时把 BOSS 镜像到屏幕另一侧
    //  旧行为：自动跟随把 BOSS 钉在视轴上；玩家侧移只靠「注视点偏移」把玩家挪开，
    //  于是玩家与 BOSS 一起偏到同一侧（实测 aimSide 满值时 玩家 ndcX −0.18 / BOSS −0.13）。
    //  现在：外层慢速积分出一个【方位角偏置】叠加到自动跟随的目标方位角上；
    //  实测 d(BOSS 屏幕 X)/d(相机 yaw) = −0.0077/deg（玩家屏幕 X 完全不受影响）
    //  ⇒ 该偏置只挪 BOSS、不挪玩家，正好用来做镜像构图。
    // ==================================================================================

    [Tooltip("【构图】把 BOSS 镜像到玩家的另一侧：玩家侧移显示在屏幕左/右时，BOSS 出现在相反一侧。\n" +
             "玩家屏幕 X ≈ −0.15 时 BOSS 目标 ≈ +0.15（玩家取胸口、BOSS 取 LockPoint 的 NDC）。\n" +
             "关掉 = 回到旧行为（只把 BOSS 钉在视轴上，玩家偏左时 BOSS 也跟着偏左）。")]
    [SerializeField] private bool enableCompositionMirror = true;

    [Tooltip("【构图】镜像系数：BOSS 目标屏幕 X = −该系数 × 玩家屏幕 X。1 = 完全对称；0.5 = BOSS 只走一半")]
    [SerializeField] private float compositionMirrorGain = 1f;

    [Tooltip("【构图】BOSS 目标屏幕 X 的上限（NDC）：防止玩家大幅侧移时把 BOSS 顶到屏幕边缘。0.30 ≈ ±288px @1920")]
    [SerializeField] private float compositionMaxTargetNdc = 0.30f;

    [Tooltip("【构图】玩家参考点高度（米）：取玩家该高度的世界点算屏幕 X（1.2 ≈ 胸口，与验收表口径一致）")]
    [SerializeField] private float compositionPlayerHeight = 1.2f;

    [Tooltip("【构图】死区（NDC）：误差小于此值不再动偏置，防止静止时微抖")]
    [SerializeField] private float compositionDeadzoneNdc = 0.02f;

    [Tooltip("【构图】外层积分速率（度/秒 per NDC）：越大构图收敛越快、越可能与内层环打架。\n" +
             "★ 2026-10-12 由 60 提到 200：玩家从左侧切到右侧时，偏置要从 −22° 走到 +7°（≈29° 的相机旋转），\n" +
             "60 时按积分速率只有 ≈17°/s ⇒ 要约 2.4s 才恢复构图（用户报「几秒后才恢复」）；\n" +
             "200 ⇒ 0.3 NDC 误差给 60°/s，反转约 0.5s 完成。与内层环（时间常数 ≈0.4s）相当但仍在其稳定区。")]
    [SerializeField] private float compositionBiasRate = 70f;

    [Tooltip("【构图】比例增益（度 per NDC）：按当前误差【立刻】给出偏置，方向反转时不用等积分慢慢走。\n" +
             "★ 稳定性判据（2026-10-14 实测定量）：闭环增益 = 本值 × 被控对象增益（实测 ≈0.011 NDC/度）\n" +
             "   ⇒ 60 时 ≈0.64（过阻尼、不过冲）；120 时 ≈1.32。确定性装置实测（斜向首次自动锁定）：\n" +
             "   120 ⇒ BOSS 屏 X 一次扫过 1.13 NDC、自动偏航 13 次换向、|角速度| P90 163°/s（= 用户报的「锁上瞬间\n" +
             "   巨幅晃动 + 惯性摆动」）；同几何把本值降下来即消失。要更快请改 compositionTargetSlewRate，\n" +
             "   不要把本值提回 100 以上（闭环增益 > 1 必欠阻尼/极限环）。\n" +
             "0 = 关闭比例项（回到纯积分：玩家从左切到右后要 2~3s 才恢复构图）。")]
    [SerializeField] private float compositionProportionalGain = 60f;

    [Tooltip("【构图】目标参考值一阶整形时间常数（秒）：把「玩家侧移量的阶跃」变成斜坡。\n" +
             "为什么需要：玩家从侧移切到前后跑时，镜像目标从 ±0.17 阶跃到 0，构图环（P+I）对阶跃欠阻尼\n" +
             "——实测相机 yaw 出现 ±2° 衰减振荡约 1.5s（用户报的「回中心后晃两下」）。整形后过冲消失，\n" +
             "而方向反转仍能 ~0.4s 完成。0 = 关闭整形（回到原行为）。")]
    [SerializeField] private float compositionRefTau = 0.2f;

    [Tooltip("【构图】偏置变化速率上限（度/秒）：把比例项/去饱和产生的「期望偏置跳变」变成有界斜坡。\n" +
             "为什么需要：玩家从侧移切回前后跑时，去饱和会把偏置期望一步跳 +23°，构图环对阶跃欠阻尼\n" +
             "⇒ 相机 yaw ±2° 衰减振荡 1.5s（用户报的「回中心后晃两下」）。限速后是斜坡输入，一阶对象无过冲。\n" +
             "120 ⇒ 26° 的偏置 0.22s 走完（反转 29° 约 0.24s，仍够快）；0 = 关闭限幅。")]
    [SerializeField] private float compositionBiasSlewRate = 120f;

    [Tooltip("【俯仰钳制】锁定时 Y 轴下限的逼近速率（单位/秒，m_YAxis 是 0..1 的 rig 混合量）。\n" +
             "为什么需要：钳制原为绝对写，在「BOSS 出屏豁免 ↔ 钳制生效」切换的那一帧会把 Y 拉一整档，\n" +
             "FreeLook 三档 rig 半径差大（0 / 5.2 / 0.9）⇒ 机位单帧跳 ~1.1m + 俯仰 ~1°（实测锁定环绕+闪避时出现）。\n" +
             "1.5 ⇒ 0.35 档位约 0.23s 走完；调大更接近原绝对写行为。")]
    [SerializeField] private float pitchLockClampSlewRate = 1.5f;

    [Tooltip("【写入端限速】自动写入路径（自动跟随/回拉/回正/构图，不含鼠标）每帧对 m_XAxis 的最大改变速率（度/秒）。\n" +
             "实测攻击 step-in 时出现过 2.7~5.9°/帧（≈800~1700°/s）的 yaw 跳变，远超各来源自身限速 ⇒ 在此统一兜底。\n" +
             "360 ⇒ 300fps 下 1.26°/帧、60fps 下 6°/帧；鼠标路径不受影响。0 或负 = 关闭兜底。")]
    [SerializeField] private float maxAppliedYawRate = 360f;

    [Tooltip("【距离限速】S5 期望距离（轨道半径）每帧的最大变化速率（米/秒）。\n" +
             "为什么需要：基线连段实测半径 5.20 → 2.20 反复塌缩（攻击 step-in 触发「目标过近」），\n" +
             "原实现「推近当帧生效」 ⇒ 机位单帧跳 0.1~0.6m = 用户报的「前后晃动」；关掉 S5 该项晃动 −71%。\n" +
             "6 ⇒ 推近 1.5m 约 0.25s（防穿墙够用）；调大更接近原行为。")]
    [SerializeField] private float distanceSlewRate = 6f;
    private float appliedDistance = -1f;

    [Tooltip("【构图】方位角偏置上限（度）：防积分饱和把镜头甩到侧面（45° 时 BOSS 约被推 +0.35 NDC）")]
    [SerializeField] private float compositionMaxBiasDeg = 45f;

    [Tooltip("【构图】镜像参考值的最大变化速率（NDC/秒）：把 compositionTargetSmooth 的阶跃变成斜坡。\n" +
             "为什么需要：玩家侧移/切向输入会让镜像目标（−玩家屏幕 X）在 ~0.15s 内阶跃 0.15 NDC（≈1.0 NDC/s），\n" +
             "构图环（P+I）被阶跃激励就欠阻尼摆两下（用户报的「BOSS 到边界弹回 / 视角来回弹」）。\n" +
             "0.5 ⇒ 0.3 NDC 的满幅反转 0.6s；0 = 关闭限速（回到 2026-10-13 前的行为）")]
    [SerializeField] private float compositionTargetSlewRate = 0.5f;

    [Tooltip("【构图】BOSS 屏幕 X 的安全边界（NDC）：|目标屏 X| 超过它 ⇒ 构图环立刻让位\n" +
             "（偏置与积分按各自速率退回 0，交还给方位角自动跟随把 BOSS 拉回画面），回到边界内侧再平滑重新接管。\n" +
             "为什么需要：构图环的职责只是「把 BOSS 放到镜像位」，一旦 BOSS 已经出框，继续推就是和自动跟随对拉，\n" +
             "必然形成「推到边界 → 弹回 → 再推」的极限环。0.8 ≈ 屏宽 90%；0 = 关闭该保护")]
    [SerializeField] private float compositionFrameGuardNdc = 0.8f;

    [Tooltip("【构图】用「增益归一化解算」代替固定比例增益（**推荐 ON**）。\n" +
             "为什么必须换：屏幕 X 对 yaw 的灵敏度 g=d(屏X)/d(yaw) 随几何变化约 20 倍\n" +
             "（相机轨道 R=5.2m 实测：BOSS 在 5m 处 g≈0.001、20m 处 g≈0.0175 NDC/度）。\n" +
             "固定 P 在远处必然闭环增益>1（自激、且离得越远越明显——正是用户 F8 实测的现象），\n" +
             "近处又跟不动。换成逐帧实测 g 再解算 ⇒ 闭环增益 = compositionSolveGain（与距离无关）。\n" +
             "OFF 回退到旧的 P+I 屏幕位置反馈（仅用于 A/B 对比，不要长期关）。")]
    [SerializeField] private bool compositionUseNormalizedSolve = true;

    [Tooltip("【构图】内环死区补偿倍数（0 = 关闭）：自动偏航跟随在 |总误差| < autoDeadzone 时不再转动，\n" +
             "所以「解算出来的偏置」若小于该死区就会被完全吞掉。用户 F8 实测：解算偏置 −3.1° < 死区 3°\n" +
             "⇒ 镜像达成度从 93%（旧 P+I 靠积分顶到 −14.3°）掉到 9%。\n" +
             "补偿 = 在解算方向上再压 autoDeadzone×本倍数，并按 |误差| 淡入（误差→0 时为 0，连续不抖）。\n" +
             "1 = 推荐；0 = 不补偿（BOSS 会更靠画面中心）。")]
    [SerializeField] private float compositionDeadzoneCompScale = 1f;

    [Tooltip("【构图】死区补偿淡入宽度（NDC）：|误差| 达到该值时补偿才给满。\n" +
             "调小 = 补偿更快到位（残差更小、但换向瞬间更急）；0 = 不淡入（阶跃，可能抖）")]
    [SerializeField] private float compositionDeadzoneCompFadeNdc = 0.08f;

    [Tooltip("【构图】解算增益（0~1）：本帧把 BOSS 屏 X 误差按实测灵敏度 g 换算成「需要的偏置」，\n" +
             "再乘本系数后按 compositionBiasSlewRate 逼近。闭环增益 = 本值（与距离无关）⇒ <1 必过阻尼。\n" +
             "0.6 = 默认（约 2 帧多收敛到 63%）；调大更快、余量变小；≥1 不建议")]
    [SerializeField] private float compositionSolveGain = 0.6f;

    [Tooltip("【构图】积分项独立上限（度，比例项另有 compositionMaxBiasDeg）。\n" +
             "为什么需要：几何退化时（BOSS 贴脸，转相机几乎不改变它的屏幕 X）误差永远磨不平，积分会一路涨到\n" +
             "45° 上限并顶死在歪角上（实测定性装置里 bias 从 18° 单调爬到 42°、积分 36°）。\n" +
             "15 ⇒ 积分只磨平模型误差，不再抢比例项的活；0 = 关闭积分项")]
    [SerializeField] private float compositionMaxIntegralDeg = 15f;

    // ==================================================================================
    //  S3：pitch（俯仰）独立化参数（母本 §五 占位表，照抄，未调优）
    //  单位口径（母本 §五 没写，此处按「与 m_YAxis.Value 同量纲（0..1 的 rig 混合量）」实现）：
    //    pitchMin/pitchMax 夹的是【自动 pitch 命令后的 m_YAxis 目标值】；
    //    pitchFollowGain 是【一阶收敛速率（1/秒）】，乘在「竖直夹角折算出的 NDC 误差」上；
    //    pitchDeadzone 是【目标竖直 NDC 误差的死区宽度】（与探针列 ndcTargetY 同量纲）。
    //  实测（2026-10-11，Play 内）：轴越大相机越高、同一目标在画面里越靠上（dNdcY/dY ≈ 1.4~3），
    //  所以控制律用负号（负反馈）。
    //
    //  ★ 2026-10-12 用户决策（S3.1）：
    //    决策 1-B —— pitchMin 由占位值 −0.3 改为 0.35：−0.3 被证明永不生效（轴自身钳 0..1，
    //      且锁定时 ApplyYawClamp 另有 yMinLocked=0.35），改成 0.35 后参数与事实一致、玩家感受不变。
    //      想让锁定态能压更低（更仰拍）要改 PlayerCameraReset 的 yMinLocked，不是这里。
    //    决策 2-A —— 新增 pitchDeadzone=0.15：目标准星落进 ±0.15 NDC 带内就不再驱动，
    //      语义与 yaw 的 autoDeadzone 一致（进带即归零 ⇒「保持在带内」而不是「钉在正中」，母本 §八.2）。
    // ==================================================================================

    [Header("pitch 独立化（S3 占位值）")]
    [Tooltip("自动 pitch 命令的下限（m_YAxis 量纲，0..1 的 rig 混合量）。\n" +
             "★ 决策 1-B：占位值 −0.3 实测永不生效（轴自身钳 0..1，且锁定时 ApplyYawClamp 另夹 yMinLocked=0.35），" +
             "故对齐为 0.35 = 真实的锁定下界（实测相机高度 ≈0.64m，腰/膝高轻微仰视）。玩家感受不变。\n" +
             "想让锁定态能压更低（更仰拍）→ 改 PlayerCameraReset 的 yMinLocked，不是这里。")]
    [SerializeField] private float pitchMin = 0.35f;

    [Tooltip("自动 pitch 命令的上限（m_YAxis 量纲）。0.6 ≈ 中 rig 偏上，实测该轴值下近距目标 ndcY ≈ −0.04（画面中心附近）")]
    [SerializeField] private float pitchMax = 0.6f;

    [Tooltip("自动 pitch 收敛速率（1/秒，凭空占位）：ΔY = −gain × 归一化竖直夹角误差 × dt。" +
             "闭环是一阶收敛，时间常数 ≈ 1/(gain × dNdcY/dY)，实测 dNdcY/dY ≈ 1.4~3 ⇒ 约 0.15~0.25s")]
    [SerializeField] private float pitchFollowGain = 3.0f;

    [Tooltip("自动 pitch 死区（单位：竖直 NDC 误差，= 探针列 ndcTargetY 的量纲）。\n" +
             "★ 决策 2-A：|ndcEquiv| ≤ 该值 → 本帧自动 pitch 增量 = 0 ⇒ 目标被【保持在带内】而不是【钉在正中】" +
             "（母本 §八.2；与 yaw 的 autoDeadzone 同语义：进带即归零）。\n" +
             "0.15 ≈ 1920×1080 下屏高 ±81px（±7.5%）；0 = 关掉死区（回到 S3 初版：恒驱到画面正中）。\n" +
             "【在哪里配置】就改这一行的代码默认值即可 —— CameraBrain 是运行时补挂的，" +
             "场景/Inspector 里的值不会被序列化保留（母本 §九.5）。")]
    [SerializeField] private float pitchDeadzone = 0.15f;

    [Header("诊断")]
    [Tooltip("模式切换时打一条日志（交接文档 S1 要求：切换时记一次）")]
    [SerializeField] private bool logModeSwitches = true;
    [Tooltip("一帧内 m_XAxis.Value 被模式写入两次时报一次 LogError（仅 Editor / Development Build）")]
    [SerializeField] private bool assertSingleWriter = true;

    private CinemachineFreeLook freeLook;

    // ---- 模式状态（探针只读）----
    private CameraMode currentMode = CameraMode.Free;
    private float modeSinceTime;
    private bool modeInitialized;

    // ---- 本帧待 apply 的意图 ----
    private FrameIntent pending;
    private bool hasPending;

    // ---- S3：探针列 pitchTarget（本帧自动 pitch 命令后的 m_YAxis 目标值；未驱动 = −1）----
    private float lastPitchTarget = -1f;

    // ---- S5：探针列 distTarget（本帧期望距离；未给出命令 = −1）----
    private float lastDistanceTarget = -1f;

    // ---- 单一写入者断言（按帧计数）----
    private int writeFrame = -1;
    private int xWritesThisFrame;
    private bool doubleWriteLogged;

    /// <summary>当前生效的取景模式（探针读取）。</summary>
    public CameraMode CurrentMode => currentMode;
    /// <summary>自动跟随死区（方位角误差，度）。<see cref="PlayerCameraReset"/> 的取景分支读取。</summary>
    public float AutoDeadzone => autoDeadzone;
    /// <summary>自动跟随最大角速度（度/秒）。</summary>
    public float MaxAutoYawRate => maxAutoYawRate;
    /// <summary>自动跟随方位角误差一阶低通时间常数（秒）。</summary>
    public float AutoYawLagTau => autoYawLagTau;
    /// <summary>yaw 自动跟随比例增益（1/秒）：角速度 = 增益 × 方位角误差。</summary>
    public float YawFollowGain => yawFollowGain;
    /// <summary>yaw 自动跟随误差源（PlayerAzimuth = 默认；CameraBearing = 母本原文口径）。</summary>
    public YawErrorSource YawErrorSourceMode => yawErrorSource;
    /// <summary>构图：是否把 BOSS 镜像到玩家另一侧（详见 <see cref="enableCompositionMirror"/>）。</summary>
    public bool EnableCompositionMirror => enableCompositionMirror;
    /// <summary>构图镜像系数。BOSS 目标屏幕 X = −系数 × 玩家屏幕 X。</summary>
    public float CompositionMirrorGain => compositionMirrorGain;
    /// <summary>构图目标屏幕 X 上限（NDC）。</summary>
    public float CompositionMaxTargetNdc => compositionMaxTargetNdc;
    /// <summary>构图玩家参考点高度（米）。</summary>
    public float CompositionPlayerHeight => compositionPlayerHeight;
    /// <summary>构图死区（NDC）。</summary>
    public float CompositionDeadzoneNdc => compositionDeadzoneNdc;
    /// <summary>构图外层积分速率（度/秒 per NDC）。</summary>
    public float CompositionBiasRate => compositionBiasRate;
    /// <summary>构图比例增益（度 per NDC）：方向反转时的快响应项。</summary>
    public float CompositionProportionalGain => compositionProportionalGain;
    /// <summary>构图目标参考值整形时间常数（秒）：阶跃 → 斜坡，压制过冲。</summary>
    public float CompositionRefTau => compositionRefTau;
    /// <summary>构图偏置变化速率上限（度/秒）：0 = 关闭。</summary>
    public float CompositionBiasSlewRate => compositionBiasSlewRate;
    /// <summary>构图方位角偏置上限（度）。</summary>
    public float CompositionMaxBiasDeg => compositionMaxBiasDeg;
    /// <summary>构图镜像参考值最大变化速率（NDC/秒）。0 = 不限速。</summary>
    public float CompositionTargetSlewRate => compositionTargetSlewRate;
    /// <summary>构图让位边界（BOSS 屏幕 X 绝对值，NDC）。0 = 关闭。</summary>
    public float CompositionFrameGuardNdc => compositionFrameGuardNdc;
    /// <summary>构图积分项独立上限（度）。</summary>
    public float CompositionMaxIntegralDeg => compositionMaxIntegralDeg;
    /// <summary>构图是否使用增益归一化解算（推荐 true）。</summary>
    public bool CompositionUseNormalizedSolve => compositionUseNormalizedSolve;
    /// <summary>构图解算增益（0~1）。</summary>
    public float CompositionSolveGain => compositionSolveGain;
    /// <summary>构图内环死区补偿倍数（0 = 关闭）。</summary>
    public float CompositionDeadzoneCompScale => compositionDeadzoneCompScale;
    /// <summary>死区补偿淡入宽度（NDC）。</summary>
    public float CompositionDeadzoneCompFadeNdc => compositionDeadzoneCompFadeNdc;
    /// <summary>模式标签最短停留（秒），S2 起为 0.15（探针/诊断用）。</summary>
    public float MinDwellTime => minDwellTime;
    /// <summary>进入当前模式的时刻（Time.time）。</summary>
    public float ModeSinceTime => modeSinceTime;
    /// <summary>本帧「想要」的模式（未经最短停留仲裁；诊断用）。</summary>
    public CameraMode DesiredMode => hasPending ? pending.desiredMode : CameraMode.Free;
    /// <summary>S3：自动 pitch 收敛速率（1/秒）。<see cref="PlayerCameraReset"/> 的俯仰分支读取。</summary>
    public float PitchFollowGain => pitchFollowGain;
    /// <summary>S3：自动 pitch 命令下限（m_YAxis 量纲）。</summary>
    public float PitchMin => pitchMin;
    /// <summary>S3：自动 pitch 命令上限（m_YAxis 量纲）。</summary>
    public float PitchMax => pitchMax;

    /// <summary>S3.1 决策 2-A：自动 pitch 死区（竖直 NDC 误差，与探针列 ndcTargetY 同量纲）。诊断只读。</summary>
    public float PitchDeadzone => pitchDeadzone;
    /// <summary>
    /// S3 探针列 pitchTarget：本帧自动 pitch 命令后的 m_YAxis 目标值（已被 pitchMin/pitchMax 夹过）。
    /// 本帧没有自动 pitch（自由态 / Recover / Regain / 被压制）时为 −1，与 S1/S2 的「占位 = −1」约定一致。
    /// </summary>
    public float PitchTarget => lastPitchTarget;

    /// <summary>
    /// S5 探针列 distTarget：本帧<b>期望距离</b>（米，相机 ↔ 玩家轨道半径）。
    /// 与 <see cref="PlayerCameraReset.DesiredDistance"/> 同值，只在本组件真正 apply 之后才可信。
    /// 未收到距离命令时为 −1。
    /// </summary>
    public float DistanceTarget => lastDistanceTarget;

    private void Awake()
    {
        freeLook = GetComponent<CinemachineFreeLook>();
    }

    /// <summary>绑定 FreeLook（<see cref="PlayerCameraReset"/> 创建 / 拿到本组件后调用）。</summary>
    public void Bind(CinemachineFreeLook fl)
    {
        if (fl != null) freeLook = fl;
    }

    /// <summary>
    /// 进 Play 时初始化俯仰轴——等价重构前 PlayerCameraReset.Start 的
    /// <c>freeLook.m_YAxis.Value = targetY</c>（文档 §9.4，必须保留等价行为）。
    /// </summary>
    public void SetInitialPitch(float value)
    {
        if (!EnsureFreeLook()) return;
        freeLook.m_YAxis.Value = value;
    }

    /// <summary>
    /// Update 相位：中键全量重置的插值写入（绝对值 X + Y）。
    /// 保留原有「重置在 Update 里推进、绝对值覆盖」的时序；重置是全量覆盖，
    /// 因此【不】参与单一写入者计数（同一帧重置收尾 + 取景接管并存是既有行为）。
    /// </summary>
    public void ApplyReset(float x, float y)
    {
        if (!EnsureFreeLook()) return;
        freeLook.m_XAxis.Value = x;
        freeLook.m_YAxis.Value = y;
    }

    /// <summary>
    /// Update 相位：玩家转视角时的俯仰钳制（现状 HandleCameraControl 语义，Free 模式同样生效）。
    /// </summary>
    public void ApplyTurnPitchClamp(float min, float max)
    {
        if (!EnsureFreeLook()) return;
        freeLook.m_YAxis.Value = Mathf.Clamp(freeLook.m_YAxis.Value, min, max);
    }

    /// <summary>LateUpdate 相位之前：<see cref="PlayerCameraReset"/> 提交本帧意图（每帧必调一次）。</summary>
    public void SubmitFrameIntent(FrameIntent intent)
    {
        pending = intent;
        hasPending = true;
    }

    private void LateUpdate()
    {
        ResolveMode();
        lastPitchTarget = -1f; // 每帧先清：只有本帧真的跑了自动 pitch 才有真值

        if (hasPending && EnsureFreeLook())
        {
            // ★ 2026-10-13 全局限速（单一写入者的最后一道闸）：
            //   实测攻击 step-in 时 m_XAxis 出现 2.7~5.9°/帧（≈800~1700°/s）的跳变 —— 远超各来源自身的限速
            //   （自动跟随 200°/s、回拉 300°/s、构图 120°/s）⇒ 一定有一条自动写入路径绕过了限速。
            //   与其逐条堵，不如在写入端统一兜底：自动写入（AddDelta / SetAbsolute）每帧对 m_XAxis 的改变量
            //   不超过 maxAppliedYawRate×dt。鼠标路径（yawWrite == None，InputProvider 直写）不受影响，
            //   手感不会被拖慢。
            //   ★ 2026-10-15 单一写入者报错修复：原实现是「先写目标值、再写限速后的值」——限速一旦生效
            //   （SetAbsolute 的 Recover 回正每帧都可能越过 maxAppliedYawRate×dt）就会在同一帧调用 WriteX 两次，
            //   被 assertSingleWriter 判成「单一写入者被破坏」刷屏 LogError。这里改成【先算出最终值、只写一次】，
            //   写入结果与原来逐字一致（限速照旧只作用于自动写入路径）。
            float yawBeforeApply = freeLook.m_XAxis.Value;
            if (pending.yawWrite != YawWrite.None)
            {
                float yawTarget = pending.yawWrite == YawWrite.AddDelta
                    ? yawBeforeApply + pending.yawValue
                    : pending.yawValue; // SetAbsolute

                // 全局限速兜底（见上方注释）：只在自动写入路径上生效
                float dYaw = Mathf.DeltaAngle(yawBeforeApply, yawTarget);
                float maxDYaw = Mathf.Max(10f, maxAppliedYawRate) * Mathf.Max(Time.deltaTime, 1e-5f);
                if (Mathf.Abs(dYaw) > maxDYaw)
                    yawTarget = yawBeforeApply + Mathf.Clamp(dYaw, -maxDYaw, maxDYaw);

                WriteX(yawTarget);
            }

            // S3：自动 pitch —— 加在当前 Y（鼠标 InputProvider 已写过的值）上，再夹进占位区间。
            // 顺序有意放在 ApplyYawClamp 之前：钳制语义（yMinLocked）保持「本帧最后一句话」。
            if (pending.hasPitchFollow)
            {
                WriteY(Mathf.Clamp(freeLook.m_YAxis.Value + pending.pitchDelta, pitchMin, pitchMax));
                lastPitchTarget = freeLook.m_YAxis.Value; // 夹取后的实际命令值 = 探针列 pitchTarget
            }

            // ApplyYawClamp 语义：锁定时俯仰下限（在 apply 时刻重新判值，与现状同帧同值）
            // ★ 2026-10-13 改为【限速逼近】而非绝对写：
            //   绝对写会在"BOSS 出屏豁免 ↔ 钳制生效"切换的那一帧把 m_YAxis 拉一整档；
            //   FreeLook 三档 rig 半径差很大（0 / 5.2 / 0.9）⇒ 机位单帧跳 ~1.1m + 俯仰 ~1°，
            //   实测锁定环绕+闪避时出现（用户报的"惯性体感的相机晃动"）。限速后同样的钳制意图但无跳变。
            if (pending.hasPitchLockClamp && freeLook.m_YAxis.Value < pending.pitchLockMin)
            {
                float curY = freeLook.m_YAxis.Value;
                float slewStep = Mathf.Max(0.05f, pitchLockClampSlewRate) * Mathf.Max(Time.deltaTime, 1e-5f);
                WriteY(Mathf.MoveTowards(curY, pending.pitchLockMin, slewStep));
            }

            // S5：期望距离（FreeLook MiddleRig 半径）。与 m_XAxis/m_YAxis 同理——
            // PlayerCameraReset 只产出期望值，由本组件统一 apply（单一写入者原则）。
            if (pending.hasDistanceCommand)
                ApplyDistance(pending.desiredDistance);
        }

        hasPending = false;
    }

    /// <summary>
    /// 模式仲裁：一帧只有一个模式生效。S1 minDwellTime = 0 ⇒ 与现状「条件满足即切换」等价。
    /// 切换时记 enterTime + 一条日志。
    /// </summary>
    private void ResolveMode()
    {
        CameraMode desired = hasPending ? pending.desiredMode : CameraMode.Free;

        if (!modeInitialized)
        {
            modeInitialized = true;
            currentMode = desired;
            modeSinceTime = Time.time;
            return;
        }

        if (desired == currentMode) return;
        if (minDwellTime > 0f && Time.time - modeSinceTime < minDwellTime) return;

        if (logModeSwitches)
            Debug.Log($"[CameraBrain] {currentMode} -> {desired} @ {Time.time:F2}");

        currentMode = desired;
        modeSinceTime = Time.time;
    }

    /// <summary>
    /// S5：唯一的「期望距离」写入通道——写 FreeLook <b>MiddleRig</b> 的 <c>m_Orbits[1].m_Radius</c>。
    ///
    /// 【为什么只写 MiddleRig】顶/底 rig 的 radius（0 / 0.9）是**俯仰轨道形状**，不是「为敌人出框拉远」；
    /// 母本 §四 S5 只规定「距离保持固定值（占位 5.2）」与两条例外的临时推近，改轨道形状属母本 §六
    /// 明确延后的手感决策。m_Orbits 会被 CinemachineFreeLook 每帧推给三个 rig（PushSettingsToRigs），
    /// 所以运行期改这里立刻生效（下一帧机位）。
    ///
    /// 值相同时不写（避免每帧无谓写 Cinemachine 序列化字段）。
    /// </summary>
    private void ApplyDistance(float distance)
    {
        if (!EnsureFreeLook()) return;
        if (freeLook.m_Orbits == null || freeLook.m_Orbits.Length < 2) return;

        float d = Mathf.Max(0.1f, distance);

        // ★ 2026-10-13 距离变化限速（自动分诊实测的依据）：
        //   基线连段里 S5 半径从 5.20 塌到 2.20（攻击 step-in 触发"目标过近"反复命中/退出），
        //   相机在 5.2m 轨道上被推近又推远 ⇒ 前后晃动；只关 S5 时晃动指标 −71%。
        //   原实现"推近当帧生效"= 半径当帧突跳 ⇒ 机位单帧 0.1~0.6m。
        //   改为有限速的逼近：仍能在 ~0.25s 内推近 1.5m（防穿墙够用），但不再单帧突跳。
        if (appliedDistance < 0f) appliedDistance = freeLook.m_Orbits[1].m_Radius;
        float maxStep = Mathf.Max(0.5f, distanceSlewRate) * Mathf.Max(Time.deltaTime, 1e-5f);
        appliedDistance = Mathf.MoveTowards(appliedDistance, d, maxStep);
        if (Mathf.Abs(freeLook.m_Orbits[1].m_Radius - appliedDistance) > 0.0005f)
            freeLook.m_Orbits[1].m_Radius = appliedDistance;
        lastDistanceTarget = appliedDistance;
    }

    /// <summary>唯一的 m_XAxis.Value 写入通道（带按帧的单一写入者断言）。</summary>
    private void WriteX(float value)
    {
        if (!EnsureFreeLook()) return;

        if (Time.frameCount != writeFrame)
        {
            writeFrame = Time.frameCount;
            xWritesThisFrame = 0;
            doubleWriteLogged = false;
        }

        xWritesThisFrame++;

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        if (assertSingleWriter && xWritesThisFrame > 1 && !doubleWriteLogged)
        {
            doubleWriteLogged = true;
            Debug.LogError($"[CameraBrain] 一帧内 m_XAxis.Value 被模式写入 {xWritesThisFrame} 次" +
                           $"（帧 {Time.frameCount}，模式 {currentMode}）——单一写入者被破坏。");
        }
#endif

        freeLook.m_XAxis.Value = value;
    }

    /// <summary>唯一的 m_YAxis.Value 写入通道（Y 轴可被钳制多次，不做单一写入者断言）。</summary>
    private void WriteY(float value)
    {
        if (!EnsureFreeLook()) return;
        freeLook.m_YAxis.Value = value;
    }

    private bool EnsureFreeLook()
    {
        if (freeLook == null) freeLook = GetComponent<CinemachineFreeLook>();
        return freeLook != null;
    }
}
