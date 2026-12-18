using System.Collections;
using Script.Base.BattleAttribute;
using UnityEngine;
using UnityEngine.Serialization;

/// <summary>
/// 玩家处决（左键触发，替换普攻）——BOSS 失衡窗口（可被处决次数 ≥1）的处决演出。
///
/// 触发链（PlayerAttack.GetLeftButton / ApplyAttackBuffer 最高优先级）：
/// 玩家自由（无 DisableControl+ / 攻击 / 技能 / 大招 / 闪避 / 受击硬直）
/// + executionRange(5m) 内存在"可被处决次数 ≥1"的实体（Poise.CanBeExecuted）→ 本次左键不普攻，改走处决。
///
/// 站位（本次改版核心：位置只按『玩家 ↔ BOSS 范围』的几何算，锚点只管朝向）：
/// ① X_total = 处决动画自身的【最大向前位移】：逐帧按处决朝向投影取最大值（只记向前，后退不计），
///    首次用 animForwardReach 配置值，之后用上一次实测值自适应（换 clip 不用手调）。
/// ② BOSS 范围 = 它 CharacterController 绑定的胶囊（水平面内即一个半径 r 的圆）；
///    玩家到 BOSS 的距离 = 玩家位置到该圆的【最短距离】= |玩家−轴心| − r（圆外一点到圆周）。
/// ③ X = 第二刀突进距离（thrustDistance）= 动画从【后退起始帧 19f】到【突刺最远点】的前推量。
///    固定处决点（起手瞬移落点）= 玩家↔BOSS 连线上、距 BOSS 范围 (X_total − X) + 落位间距 的那一点：
///    比旧版【只退 X_total】整整近了 X —— 第一刀（19f 结束）刀尖因此基本能碰到 BOSS 的 CC。
/// ④ 位移分段（本次改版）：位置仍由动画前推 f(t) 驱动，但叠加一个【后撤量 retreat(t)】——
///    19f（第一刀结束）→ 26f 沿处决朝向后退 X，让出第二刀突刺的跑道；26f 起第二刀按动画自身
///    前推突进，正好把 X 走回来，精准落回【距 BOSS 范围一个落位间距】的处决锚点。
///    即 位置 = 固定处决点 + 朝向 × ( f(t) − retreat(t) )，retreat(t) = 0 → X（19f→26f，SmoothStep）。
///    第二刀之后（35f 起）动画自身回撤，位置照旧跟随，其余逻辑不变。
/// ⑤ 朝向：一律以 BOSS 内的 ExecutionAnchor 为准 = 站位点 → 锚点 的水平方向（与玩家从哪边来无关）：
///    动画前冲方向因此恒指向锚点，落点稳定；锚点找不到才退回『站位点 → 身体中心』。
/// ⑥ 起手顺序：立刻强制转向 → 位移到固定处决点 → 播动画。
/// ⑦ 演出节奏（本次优化）：动画到 bossReleaseFrame(默认 47f) 就【解除 BOSS 压制：解冻 + 立刻播受击 +
///    失衡条倒计时恢复】，同时特写开始按动画进度往正常相机拉，到 controlReleaseFrame(60f) 完全回归
///    （交还瞬间 0 跳变）；玩家控制仍在 60f 交还。
/// ⑧ 演出期两道硬锁（LateUpdate，跑在动画根运动之后）：
///    【朝向锁】每帧重申"面朝锚点"——让"处决必须面朝那个方向"成为硬约束，clip 的根旋转不再叠加到朝向；
///    【位置锁（动画驱动）】演出期位置 = 固定处决点 + 朝向 × ( 累计动画前进量 − 后撤量 )，
///    前进量取自 Animator.deltaPosition（动画自身的根位移）。于是 clip 的横向分量、根旋转带偏、
///    外部脚本/物理的推挤（实测出现过 5~13m/s 的额外前推把 X 污染成 13m/26m）全部被抵消，落点只由 X 决定。
///
/// 动画：播 GhostSamurai_Execution03_Root（Player.controller 的 Execution 状态，无伤害帧）；
/// 播到 bossReleaseFrame（47f ≈ 1.57s）解除 BOSS 压制（解冻 + 按玩家方位立刻播四向受击 + 失衡条恢复），
/// 播到 controlReleaseFrame（60f ≈ 2.0s）恢复玩家控制并以 locomotionFade(0.2s) 过渡回 Locomotion
/// （不再等整段 4.1s 播完）；特写在 47f→60f 之间按动画进度拉回正常相机，60f 完全回归（0 跳变）。
///
/// 攻击输入替换（带强制锁，失衡瞬间无需特地停下攻击再点左键）：
/// 订阅 Poise.OnImbalance/OnImbalanceEnd——失衡瞬间只"关窗重计时"，不做任何记账；
/// 窗口 = BOSS 失衡全局缓速完全结束 + executionSwapDelay(0.3s) 之后才开放
/// （锁内攻击输入被处决吞掉、不放普攻，挂成待发）。
/// 开窗后：此刻正在普攻或已有攻击预输入 → 置"处决待发"，攻击链一结束（恢复自由）立即自动接处决；
/// 攻击预输入在 ApplyAttackBuffer 处同样被处决拦截。锁内左键一律走普攻、技能/大招不算普攻输入。
///
/// 控制：起手即 DisableControl+（禁移动/攻击/技能/大招/闪避，单锁单释），直到动画完全播完才解除；
/// 另加攻击锁双保险（位移锁）。处决期间的位移/转向由本组件独占（已 CancelAttackRotate）。
///
/// BOSS：沿用玩家大招完全相同的压制口径——SuppressAI（Animator 停机 + 禁行为脚本）
/// + 失衡倒计时暂停（失衡条冻结）；演出期开穿体（关掉会推人的碰撞源，不做角色间推挤），
/// 结束时原样还原、不移动任何一方（避免恢复瞬间把 BOSS 弹开）。
///
/// 特写（要求：玩家在左、BOSS 在右、偏向玩家、能看到一点玩家背后，主要看到玩家武器）：
/// 专用高优先级 vcam（Body/Aim 清空，协程直控机位）。机位在"玩家右手侧后方"——
/// 侧向偏移把玩家推向画面左侧、BOSS 推向右侧；机位本身在玩家身后偏侧，
/// 因此画面里能看到玩家背影；视线焦点偏向玩家并按武器（Katana hitbox 挂点）位置加权，
/// 保证武器在画面中心区域。
/// </summary>
public class PlayerExecution : MonoBehaviour
{
    [Header("处决触发")]
    [Tooltip("可处决目标的搜索半径（米）：玩家位置到 BOSS 范围（CharacterController 胶囊表面）的最短距离")]
    [SerializeField] private float executionRange = 5f;
    [Tooltip("落位间距（米）：第一刀结束(19f) / 第二刀突刺的落点 = 玩家【根节点】距 BOSS 范围" +
             "（CharacterController 胶囊表面）的距离（1m ≈ 刀长够得着身体、又不穿模）。" +
             "起手站位 = BOSS 范围外 (X_total − X) + 本值：动画第一刀段自己前推 (X_total − X)，" +
             "19f 正好把第一刀送到本值处；随后后退 X、第二刀再突进 X，落回同一处（见 thrustDistance）")]
    [SerializeField] private float executionLandingGap = 1f;
    [Tooltip("处决结束交还控制时，沿「远离 BOSS」方向额外后退的距离（米）。" +
             "2026-10-22 用户反馈：处决完会离 BOSS 太近、像卡在一起，默认 +1m")]
    [SerializeField] private float executionEndExtraDistance = 1f;
    [Tooltip("处决动画沿【锁定朝向】能推进的最大距离 X_total（米）：只在朝向锁+轨迹锁生效时统计，所以就是" +
             "clip 沿角色 forward 的真实前推量（本 clip 实测 2.8m；旧的 5.15 是“弧线绕行”口径下的虚高值）。" +
             "起手站位必须退到 (X_total − 第二刀突进距离 X) + 落位间距，否则动画冲起来会顶进 BOSS。" +
             "程序每次都会用实测的【最大前推量】自适应覆盖本配置（只记向前，后退不计），所以只有本次播放的第一把用它")]
    [SerializeField] private float animForwardReach = 2.8f;
    [Tooltip("动画前推量 X 的合理上限（米）：实测值超过它就判为坏值（被外部位移污染）→ 夹住并丢弃重测。" +
             "本 clip 正常 2.8m；设 8m 既容得下换 clip，又能挡住实测出现过的 13m / 26m 这类离谱值")]
    [SerializeField] private float animForwardReachMax = 8f;
    [Tooltip("第二刀突进距离 X（米）：动画从【后退起始帧 retreatStartFrame(19f)】到【突刺最远点】的前推量。" +
             "第一刀结束后沿处决朝向【后退 X】让出跑道，第二刀再突进 X 精准落回处决锚点；" +
             "起手瞬移距离也因此从 X_total 缩短为 X_total − X（第一刀不再够不着）。" +
             "首次播放用它，之后用上一次实测值自适应（日志里会打印实测）")]
    [SerializeField] private float thrustDistance = 1.1f;
    [Tooltip("突进距离 X 的合理上限（米）：实测值超过它就判为坏值 → 夹住")]
    [SerializeField] private float thrustDistanceMax = 4f;
    [Tooltip("第一刀额外贴近量（米）：把起手瞬移点与第一刀整体再往 BOSS 拉近这么多 —— " +
             "刀尖够不到处决标记点就继续调大。做法是把【后退距离】同步加大同样的量，" +
             "26f 后退点与第二刀突刺落点完全不变，只有第一刀那段更近。" +
             "若日志『第一刀段最前点』不再变小、或出现『软墙触发』，说明已被 minGapFromBody 挡住，" +
             "需要一起调小 minGapFromBody")]
    [SerializeField] private float firstHitExtraClose = 0.3f;
    [Tooltip("后退起始帧：处决动画播到这一帧（= 第一刀结束）开始沿处决朝向后撤")]
    [SerializeField] private float retreatStartFrame = 19f;
    [Tooltip("后退结束帧：退到这一帧停止后撤，随即开始第二刀向前突刺（后退距离 = X）")]
    [SerializeField] private float retreatEndFrame = 26f;
    [Tooltip("起手位移时长（秒）：远距离高速位移与近距离强制矫正共用同一段时间")]
    [SerializeField] private float approachDuration = 0.2f;
    [Tooltip("身体半径钳制上限（米）：Hurtbox 尺寸异常（含武器盒等）时防自动几何算歪（仅日志/兜底用）")]
    [SerializeField] private float bodyRadiusMax = 1.2f;

    [Header("处决朝向锚点（推荐，可选）")]
    [Tooltip("BOSS 层级内此名的空物体 = 处决朝向锚点。**朝向只取水平方向，高度完全忽略**——" +
             "玩家处决时面朝它的方向（站位点 → 锚点），所以不管玩家从哪个方向起手，" +
             "动画前冲都朝锚点、落点都稳定。它同时还是特写焦点（高度参与取景，贴地会被自动抬到胸口附近）。" +
             "找不到则退回『站位点 → 自动身体中心』")]
    [SerializeField] private string executionAnchorName = "ExecutionAnchor";
    [Tooltip("勾选=改用锚点自身的 forward 当玩家朝向（朝向完全由你在场景里旋转锚点决定，" +
             "与锚点位置、玩家来向都无关）；默认=朝锚点本身（推荐：任何来向落点都稳）")]
    [SerializeField] private bool executionAnchorUseRotation;

    [Header("处决替换强制锁")]
    [Tooltip("失衡【全局缓速结束】后再等这么久（秒）才开放处决替换窗口；" +
             "锁内攻击输入被处决吞掉（不放普攻），挂成待发，开窗即起手")]
    [SerializeField] private float executionSwapDelay = 0.3f;

    [Header("处决动画")]
    [Tooltip("处决动画状态名（Player.controller 上的状态，motion = GhostSamurai_Execution03_Root）")]
    [SerializeField] private string executionStateName = "Execution";
    [Tooltip("处决期间保留动画自带的 Root Motion（本 clip 有大幅前冲）。" +
             "关掉=原地播（此时 X 视作 0，起手站位只退到 BOSS 范围外一个落位间距处）")]
    [SerializeField] private bool keepAnimRootMotion = true;
    [Tooltip("软墙硬下限（米）：玩家根节点到 BOSS 范围（胶囊表面）绝不允许比它更近。" +
             "实际生效软墙 = max(胶囊半径 + 本值, 受击盒半径 + 0.2) → 玩家根节点永远进不了 " +
             "BOSS 身体圆柱，任何配置误差都不会再出现穿模/穿过 BOSS（触发时打印告警）")]
    [FormerlySerializedAs("minGapFromPlace")]
    [SerializeField] private float minGapFromBody = 0.85f;
    [Tooltip("恢复控制的时间点（处决动画第几帧）：30fps clip → 60f = 2.0s")]
    [SerializeField] private float controlReleaseFrame = 60f;
    [Tooltip("提前解除 BOSS 压制的帧号：处决动画播到这一帧就【解冻 BOSS（Animator 恢复 + 脚本还原）" +
             "+ 立刻播受击动画 + 恢复失衡条倒计时】（原先是等到交还帧才做）。受击方向仍按玩家此刻方位判定")]
    [SerializeField] private float bossReleaseFrame = 47f;
    [Tooltip("处决音效帧号：玩家普通攻击挥刀音（用户 2026-10-21 指定 12f）")]
    [SerializeField] private float executionSwingSoundFrame = 12f;
    [Tooltip("处决音效帧号：BOSS 受击音原调（用户 2026-10-21 指定 13f）")]
    [SerializeField] private float executionHitSoundFrame = 13f;
    [Tooltip("处决音效帧号：BOSS 受击音降调（用户 2026-10-21 指定 32f）")]
    [SerializeField] private float executionHitLowSoundFrame = 32f;
    [Tooltip("处决音效帧号：PlayerExecution2 拔出（用户 2026-10-21 指定 48f）")]
    [SerializeField] private float executionPulloutSoundFrame = 48f;
    [Tooltip("特写开始回拉的帧号：从这一帧到 controlReleaseFrame 之间按【动画进度】把特写平滑拉回正常相机，" +
             "到交还帧完全回归（交接 0 跳变）；默认与 bossReleaseFrame 同帧")]
    [SerializeField] private float closeupReturnFrame = 47f;
    [Tooltip("恢复控制时过渡回 Locomotion 的混合时长（秒）")]
    [SerializeField] private float locomotionFade = 0.2f;

    [Header("处决伤害契约（新增机制：处决 = 收尾段的伤害主体，不再是 0 伤害纯演出）")]
    [Tooltip("处决固定伤害（默认 100）。配置位置：Config/PlayerConfig.xlsx → PlayerAttack 表的 executeDamage" +
             "（表键与字段同名，PlayerConfigApplier 反射直接匹配；xlsx 值优先，Inspector 值仅作兜底）。" +
             "处决不走武器 Hitbox/动画伤害帧，这是它唯一的伤害出口，全程只结算一次（executeDamageFrame 帧）。" +
             "【固定值口径（2026-10-16 起）】不再按战意比例做线性档位缩放（原 executeWillScaleMin/Range 已删除），" +
             "只受两个既有倍率影响：① 战意凌然（will≥100）固定 ×(1+burstAttackBuff/100)，读 PlayerBattleWill 表、与大招同口径；" +
             "② BOSS 失衡易伤 ×imbalanceVulnMultiplier（Health.TakeDamage 内自动结算，处决只在失衡窗口内发生）")]
    [SerializeField] private float executeDamage = 100f;
    [Tooltip("处决伤害结算帧（处决动画第几帧）：默认 45f —— 第二刀突刺命中之后、" +
             "bossReleaseFrame(47f) 解冻 BOSS 之前，先掉血再由 ReleaseSuppression 播受击/倒地，表现与伤害同拍。" +
             "程序会把它夹在交还帧(controlReleaseFrame)之前")]
    [SerializeField] private float executeDamageFrame = 45f;
    [Tooltip("处决后回复的战意（PlayerAttack 表 executeWillRestore）：数值方案靠它让处决后 ≤7 秒攒满 200%")]
    [SerializeField] private float executeWillRestore = 130f;

    [Header("处决特写")]
    [Tooltip("特写视野角")]
    [SerializeField] private float closeupFov = 40f;
    [Tooltip("机位：玩家背后偏移（米，沿 玩家→BOSS 轴反向。正值=机位在玩家身后，能看到玩家背后）")]
    [SerializeField] private float closeupBackOffset = 0.9f;
    [Tooltip("机位：侧向偏移（米，沿 closeupSideSign 指定的玩家侧向。越大玩家越贴画面左、BOSS 越靠右）")]
    [SerializeField] private float closeupSideOffset = 1.7f;
    [Tooltip("机位高度（米，相对玩家脚下）")]
    [SerializeField] private float closeupHeight = 1.4f;
    [Tooltip("特写拉远倍率（1 = 原机位；2 = 玩家在屏幕上的大小缩小为原来的 50%）：" +
             "只沿【看向焦点 → 机位】方向后退，看向点与构图方向完全不变，" +
             "所以玩家和 BOSS 一起等比缩小、画面左右关系不动；越大离玩家越远")]
    [SerializeField] private float closeupDistanceScale = 1.43f;
    [Tooltip("视线焦点偏向玩家的比例（0=只看 BOSS，1=只看玩家）")]
    [Range(0f, 1f)] [SerializeField] private float closeupLookBias = 0.6f;
    [Tooltip("视线焦点再偏向武器的比例（0=只看角色中心，1=只看武器）：主要要看到玩家武器")]
    [Range(0f, 1f)] [SerializeField] private float closeupWeaponBias = 0.35f;
    [Tooltip("焦点高度（米，相对玩家脚下）")]
    [SerializeField] private float closeupFocusHeight = 1.15f;
    [Tooltip("视线跟随阻尼（越大越紧跟武器，越小越稳）")]
    [SerializeField] private float closeupLookSharp = 5f;
    [Tooltip("特写机位侧向翻转：勾选=机位换到玩家另一侧（画面左右对调，手动兜底用）")]
    [SerializeField] private bool closeupFlipSide;
    [Tooltip("特写画面左右自动校验：接管相机后用引擎投影确认「玩家在左、BOSS 在右」，不满足自动翻侧")]
    [SerializeField] private bool closeupAutoVerifySide = true;
    [Tooltip("进入特写混合时长（秒）")]
    [SerializeField] private float closeupBlendIn = 0.2f;
    [Tooltip("兜底用的退出特写混合时长（秒）：正常路径由 closeupReturnFrame → controlReleaseFrame 按动画进度回归，" +
             "只有演出被中断（没走到回拉帧）时才用这段补过渡")]
    [SerializeField] private float closeupBlendOut = 0.3f;

    [Header("调试")]
    [Tooltip("在 Console 输出处决流程日志")]
    [SerializeField] private bool debugLog = true;

    // ===== 组件引用 =====
    private Animator animator;
    private IMovementProvider movementProvider;
    private PlayerAttack attack;
    private PlayerSkill skill;
    private PlayerUltimateSkill ultimate;
    private PlayerDodge dodge;
    private PlayerHurtController hurt;
    private PlayerGuardController guard;
    private Script.Player.KatanaAnimationEvents katanaEvents;

    // ===== 运行期状态 =====
    private bool isExecuting;
    private Poise execPoise;              // 被处决实体的失衡组件（处决次数持有者）
    private Transform execAnchor;         // 被处决实体战斗锚点（BOSS 根）
    private BossAIController execBossAI;  // 被处决 BOSS 的 AI（压制/释放）
    private Vector3 execAxis;             // 玩家处决朝向（水平单位方向 = 站位点 → 锚点；起手快照）
    private Transform execAnchorPoint;    // BOSS 体内处决朝向锚点（可选；没有则用 execBodyCenter）
    private Vector3 execBodyCenter;       // 目标身体中心（髋骨 → Hurtbox 包围盒中心 → 根 + 0.9m）
    private float execBodyRadius;         // 目标身体水平半径（Hurtbox 包围盒；兜底/软墙用）
    private CharacterController execBossCC; // BOSS 范围 = 它 CharacterController 绑定的胶囊
    private Vector3 execBodyAxis;         // BOSS 范围轴心（只取水平坐标；距离/站位/软墙的基准）
    private float execBodyCr;             // BOSS 范围半径（胶囊半径；没有 CC 时 = execBodyRadius）
    private float execLandingGap;         // 本次落位间距（动画冲完后距 BOSS 范围的距离）
    private Quaternion execLockRot;       // 处决全程锁定的朝向（站位点 → 锚点）
    private Vector3 execStandPoint;       // 固定处决点：玩家↔BOSS 连线上、距 BOSS 范围 X+落位间距 的点
    private bool execNeedApproach;        // 是否需要位移（已在固定点 ±2cm 内则只转向）
    private float execMoveDistance;       // 本次起手需要位移的距离（诊断）
    private bool execFarApproach;         // true=距离 > X+间距（高速位移）；false=近距离强制矫正
    private bool playerBlockerWasEnabled = true; // 演出前玩家 CharacterBlocker 的启用状态（EndPassThrough 原样还原）
    private float execThrust;             // 本次采用的第二刀突进距离 X（= 后退距离）
    private float lastMeasuredThrust;     // 上一次实测的突进距离（自适应；<0.05 = 用配置值）
    private float retreatStartNt = 1f;    // 后退起始帧的归一化时间（进处决状态后按 clip 帧率换算）
    private float retreatEndNt = 1f;      // 后退结束帧的归一化时间
    private float fwdAtRetreatStart;      // 后退起始帧的动画前推量（实测 X 用）
    private bool retreatMarked;           // 是否已记录后退起始帧的前推量
    private bool retreatEndLogged;        // 后退结束诊断只打一次

    // 动画前推量自适应 / 软墙兜底
    private float lastMeasuredForward;    // 上一次实测的动画前推峰值（下一次直接用它，免手工调）
    private bool animRootMotionPrev;      // 演出前 Animator.applyRootMotion 原值（原地模式用）
    private bool clampActive;             // 软墙是否生效
    private Vector3 clampAxis;            // 软墙中心（BOSS 范围轴心，水平）
    private bool clampHit;                // 本次演出软墙是否触发过（诊断）
    private bool clampHitAtAnchor;        // 软墙在"后退走完"的第二刀/锚点段才触发：这才是真的配置偏小
    private float execAnimTravel;         // 本次起手实际采用的动画前推量 X（自适应值或配置值）
    private Vector3 execAxisFlat;         // 处决朝向的水平分量（软墙/测量用）
    private float fwdPeakUnclamped;       // 软墙截断【之前】的真实最大前推峰值（自适应 X 用它）
    private float wallFromAxis;           // 本次软墙生效值：玩家根节点到轴心的最小水平距离
    private Vector3 execSideFlat;         // 处决朝向的右手侧（横向偏离诊断用）
    private float lineMaxForward;         // 轨迹锁上限：沿连线最多能前进多少（= 撞到软墙之前）
    private bool measureActive;           // 只在动画段统计 X（位移到固定处决点那段不算）
    private float execRawForward;         // 动画段累计的"原始前推量"（不受轨迹锁/软墙截断影响）
    private Vector3 lastLockPos;          // 上一帧约束后的位置（用来拆出"本帧真实位移"）
    private float execLatMax;             // 诊断：动画段观测到的最大横向偏离（>0.1 说明有外部推力）
    private float execExternalForward;    // 诊断：动画之外（外部脚本/物理）额外推的前向量（已被位置锁抵消）
    private bool lineClampHit;            // 诊断：轨迹锁是否截断过动画（= X 配小了）

    // 演出期碰撞解耦（站位贴进 BOSS 身体，必须停掉角色互推，否则会被物理推出去）
    private Script.Base.Hitbox.CharacterBlocker playerBlockerRef;
    private CharacterController playerCCRef;
    private Transform passThroughAnchor;   // 演出期解耦的 BOSS 锚点（收尾补回自忽略用）
    private readonly System.Collections.Generic.List<GameObject> hiddenCapsules = new System.Collections.Generic.List<GameObject>();
    private readonly System.Collections.Generic.List<Collider> ignoredPairs = new System.Collections.Generic.List<Collider>();
    private int execStateHash;
    private Coroutine executionAudioRoutine;  // 处决音效排程协程（中断时停掉，防止演出结束后还在响）

    // 攻击输入替换（失衡瞬间）
    private readonly System.Collections.Generic.List<Poise> watchedPois = new System.Collections.Generic.List<Poise>();
    private readonly System.Collections.Generic.List<BossAIController> watchedBosses = new System.Collections.Generic.List<BossAIController>();
    private bool pendingExecute;          // 处决待发：替换窗口内出现攻击输入/预输入，攻击链结束即自动接处决
    private float nextPoiseRefresh;       // 订阅刷新节流（防每帧 FindObjectsOfType）
    // 处决替换强制锁：失衡 → 全局缓速结束 → 再 executionSwapDelay 秒 → 才开窗
    private bool windowPending;           // 失衡已触发，等缓速结束 + 强制锁计时
    private bool windowOpen;              // 替换窗口开放中（攻击/预输入可被替换为处决）
    private float windowOpenAt = -1f;     // 强制锁结束时刻（unscaled，<0 = 未起计时）

    // 提前解冻 BOSS / 特写回拉（本次优化：动画 47f 起解冻 + 开始回拉，60f 完全回归）
    private bool bossReleased;            // BOSS 压制是否已解除（提前解除后兜底不重复）
    private float bossReleaseNt = 1f;     // 解除压制的归一化时间（进处决状态后按 clip 帧率换算）
    private bool execDamageApplied;       // 本次处决伤害是否已结算（帧驱动，一次；防重复掉血）
    private float execDamageNt = 1f;      // 处决伤害结算帧的归一化时间（进状态后按 clip 帧率换算）
    private int execDamageDealt;          // 本次处决契约伤害（诊断用）
    private float camReturnNt = 1f;       // 特写开始回拉的归一化时间
    private bool camReturnStarted;        // 特写是否已开始回拉
    private bool camReturnDone;           // 特写是否已完全回归正常机位
    private Vector3 camReturnFromPos;     // 回拉起点机位/朝向/FOV（回拉帧那一刻的机位）
    private Quaternion camReturnFromRot;
    private float camReturnFromFov;

    // 特写相机
    private GameObject camGo;
    private Cinemachine.CinemachineVirtualCamera vcam;
    private Cinemachine.CinemachineFreeLook freeLook;
    private Cinemachine.CinemachineInputProvider camInput;
    private PlayerCameraReset camReset;
    private bool camResetWasEnabled = true;
    private Vector3 camBlendFromPos;
    private float camBlendFromFov = 45f;
    private Vector3 lookSmoothed;
    private float closeupSideSign = 1f;   // 机位侧向符号（closeupFlipSide + 自动校验共同决定）
    private bool sideVerified;            // 画面左右是否已校验
    private Cinemachine.CinemachineBrain brain;                 // 相机大脑（特写期间强制硬切）
    private Cinemachine.CinemachineBlendDefinition prevBlend;   // 演出前的默认混合（结束还原）
    private bool blendSaved;

    /// <summary>处决演出中（普攻攻速等演出冲突逻辑据此让位）。</summary>
    public bool IsExecutionActive => isExecuting;

    private void Start()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        attack = GetComponent<PlayerAttack>();
        skill = GetComponent<PlayerSkill>();
        ultimate = GetComponent<PlayerUltimateSkill>();
        dodge = GetComponent<PlayerDodge>();
        hurt = GetComponent<PlayerHurtController>();
        guard = GetComponent<PlayerGuardController>();
        katanaEvents = GetComponent<Script.Player.KatanaAnimationEvents>();
        execStateHash = Animator.StringToHash(executionStateName);
        EnsurePoiseSubscriptions();
    }

    private void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        EnsurePoiseSubscriptionsLazy();
        TickExecutionWindow();
        TickPendingExecute();
    }

    private void OnDestroy()
    {
        foreach (var p in watchedPois)
        {
            if (p == null) continue;
            p.OnImbalance.RemoveListener(OnTargetImbalance);
            p.OnImbalanceEnd.RemoveListener(OnTargetImbalanceEnd);
        }
        watchedPois.Clear();
    }

    // ===== 失衡瞬间的攻击输入替换 =====

    /// <summary>
    /// 订阅场景内所有 Poise 的失衡事件（实体数量极少，列表缓存；实体后加载时按秒节流补订）。
    /// </summary>
    private void EnsurePoiseSubscriptions()
    {
        watchedPois.RemoveAll(x => x == null);
        watchedBosses.RemoveAll(x => x == null);
        foreach (var p in UnityEngine.Object.FindObjectsOfType<Poise>())
        {
            if (p == null || watchedPois.Contains(p)) continue;
            watchedPois.Add(p);
            p.OnImbalance.AddListener(OnTargetImbalance);
            p.OnImbalanceEnd.AddListener(OnTargetImbalanceEnd);
            var ai = ResolveBossAI(ExecutionAnchor(p.transform));
            if (ai != null && !watchedBosses.Contains(ai)) watchedBosses.Add(ai);
        }
    }

    /// <summary>
    /// 失衡全局缓速（失衡冲击演出 0.1x 1 秒）是否仍在进行：进行中不起手处决（用户口径——
    /// 必须等缓速"完全结束"，此刻玩家的攻击预输入与攻击输入才能变为处决）。
    /// </summary>
    private bool IsImbalanceImpactActive()
    {
        for (int i = 0; i < watchedBosses.Count; i++)
        {
            var b = watchedBosses[i];
            if (b != null && b.IsImbalanceImpactActive) return true;
        }
        return false;
    }

    /// <summary>订阅兜底刷新：列表为空（实体晚于玩家加载/被销毁）时按秒节流重扫一次。</summary>
    private void EnsurePoiseSubscriptionsLazy()
    {
        if (watchedPois.Count > 0 && !watchedPois.Exists(x => x == null)) return;
        if (Time.unscaledTime < nextPoiseRefresh) return;
        nextPoiseRefresh = Time.unscaledTime + 1f;
        EnsurePoiseSubscriptions();
    }

    /// <summary>
    /// 失衡瞬间：**关窗并重新计时**，不做任何"处决待发"记账。
    /// 这是强制锁的起点——失衡瞬间正在进行的攻击/突刺/演出不能被当成处决输入
    ///（实测 bug：没按任何攻击键却触发了处决，就是失衡当帧的旧攻击标记被当成了输入）。
    /// </summary>
    private void OnTargetImbalance()
    {
        if (isExecuting) return;
        bool wasOpen = windowOpen;
        windowOpen = false;
        windowPending = true;
        windowOpenAt = -1f;
        pendingExecute = false;
        if (debugLog)
            Debug.Log("[Execution] 失衡触发：处决替换窗口关闭" + (wasOpen ? "（重开计时）" : "")
                + "；全局缓速结束后再等 " + executionSwapDelay.ToString("0.00") + "s 才开窗");
    }

    /// <summary>失衡结束（失衡条回满、可被处决次数已重置）：关窗并清待发。</summary>
    private void OnTargetImbalanceEnd()
    {
        windowOpen = false;
        windowPending = false;
        windowOpenAt = -1f;
        pendingExecute = false;
    }

    /// <summary>
    /// 强制锁推进：① 等失衡全局缓速完全结束 → ② 再等 executionSwapDelay 秒 → ③ 开窗。
    /// 开窗之后，"此刻正在进行的普攻 / 此刻已有的攻击预输入"才开始被替换为处决
    /// （技能与大招借用攻击标记，不算普攻输入，不参与替换）。
    /// </summary>
    private void TickExecutionWindow()
    {
        if (windowPending)
        {
            if (IsImbalanceImpactActive()) return;         // ① 全局缓速未结束：继续等
            if (windowOpenAt < 0f)                         // 缓速刚结束：起强制锁计时
            {
                windowOpenAt = Time.unscaledTime + Mathf.Max(executionSwapDelay, 0f);
                if (debugLog)
                    Debug.Log("[Execution] 失衡全局缓速结束：强制锁 " + executionSwapDelay.ToString("0.00")
                        + "s 后开放处决替换");
                return;
            }
            if (Time.unscaledTime < windowOpenAt) return;   // ② 强制锁中：左键被处决吞掉（见 TryExecute）
            windowPending = false;
            windowOpen = true;
            if (debugLog) Debug.Log("[Execution] 处决替换窗口已开放（攻击/攻击预输入可被替换为处决）");
        }

        // ③ 开窗后：此刻正在普攻、或已有攻击预输入 → 处决待发（攻击链一结束即接处决）
        if (!windowOpen || isExecuting || pendingExecute || attack == null) return;
        if (skill != null && skill.IsSkillActive) return;              // 突刺借用攻击标记：不算普攻输入
        if (ultimate != null && ultimate.IsUltimateActive) return;     // 大招演出有自己的编排
        if (!attack.IsAttacking && !attack.attackBuffered) return;     // 无攻击输入：不主动触发
        pendingExecute = true;
        if (debugLog)
            Debug.Log("[Execution] 窗口内检测到攻击输入（" + (attack.attackBuffered ? "预输入" : "普攻中")
                + "）：攻击链结束即接处决");
    }

    /// <summary>处决待发推进：玩家一恢复自由就尝试起手（不成手=超距/无目标，本次替换作废）。</summary>
    private void TickPendingExecute()
    {
        if (!pendingExecute || isExecuting) return;
        if (!windowOpen) return;     // 强制锁内：待发继续挂起（不消费、不丢失）
        if (!IsPlayerFree()) return; // 攻击链还没结束：这正是"攻击被替换处决"的等待窗口
        pendingExecute = false;
        TryExecute();
    }

    // ===== 触发 =====

    /// <summary>
    /// 左键入口（PlayerAttack.GetLeftButton 在起手普攻之前调用）：
    /// 条件齐备则起手处决并返回 true（本次左键被处决消费，不普攻）。
    /// 条件：未在处决中、玩家自由、5m 内存在可被处决次数 ≥1 的实体。
    /// </summary>
    public bool TryExecute()
    {
        if (isExecuting) return false;
        if (animator == null || movementProvider == null) return false; // Start 未跑（首帧/未挂载）
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return false;
        if (!IsPlayerFree()) return false;

        Transform anchor;
        var poise = FindExecutionTarget(out anchor);
        if (poise == null || anchor == null) return false;

        // 强制锁：失衡 → 全局缓速 → 再 executionSwapDelay 秒之内不起手（起手会把 0.2s 位移与 2s 动画
        // 一起拖进 0.1 倍速）。但这次攻击输入仍被"处决"吞掉并挂成待发——锁内绝不放普攻出去，
        // 否则表现就是"失衡后连打两下普攻才处决"（实测）。窗口一开、攻击链一结束就起手。
        if (!windowOpen)
        {
            if (!windowPending) return false;   // 不在失衡锁内：照常普攻
            pendingExecute = true;              // 锁内输入 → 待发（不丢失）
            if (debugLog) Debug.Log("[Execution] 强制锁内：本次攻击输入被处决吞掉，开窗即起手");
            return true;
        }

        StartExecution(poise, anchor);
        return true;
    }

    /// <summary>
    /// 自由状态判定：无 DisableControl+ / 不在攻击、技能、大招、闪避、受击硬直中。
    /// 格挡中视为自由（处决优先级高于格挡，起手时打断格挡走 NotifyAttackBreak）。
    /// </summary>
    private bool IsPlayerFree()
    {
        if (guard != null && guard.IsControlLocked) return false; // DisableControl+（破防/反应）持锁
        if (attack != null && attack.IsAttacking) return false;
        if (skill != null && skill.IsSkillActive) return false;
        if (ultimate != null && ultimate.IsUltimateActive) return false;
        if (dodge != null && dodge.IsRollActionLocked) return false;
        if (hurt != null && hurt.IsStunned) return false;
        return true;
    }

    /// <summary>
    /// 索敌：executionRange 内"可被处决次数 ≥1"的最近实体（锚点归一到 BOSS 根，照大招口径）。
    /// 距离口径 = 玩家位置 → BOSS 范围（CharacterController 胶囊表面）的最短距离；
    /// 目标没有 CC 时才退回"到锚点"的距离，保证没有 CC 的普通实体也能处决。
    /// </summary>
    private Poise FindExecutionTarget(out Transform anchor)
    {
        anchor = null;
        Poise best = null;
        float bestDist = executionRange;
        foreach (var p in UnityEngine.Object.FindObjectsOfType<Poise>())
        {
            if (p == null || !p.CanBeExecuted) continue;
            // 尸体不可处决：Poise 死亡冻结会把可被处决次数清零，但死亡边沿到冻结生效之间最多有 1 帧空窗
            // （2026-10-18 需求③「BOSS 死亡后失衡条不再恢复」的配套兜底）
            var hp = p.GetComponentInParent<Health>();
            if (hp != null && hp.IsDead()) continue;
            var a = ExecutionAnchor(p.transform);
            if (a == null) continue;
            var cc = ResolveBodyCapsule(a);
            float d = cc != null
                ? BodySurfaceDistance(cc, transform.position)
                : Vector3.Distance(transform.position, a.position);
            if (d <= bestDist) { bestDist = d; best = p; anchor = a; }
        }
        return best;
    }

    /// <summary>属性组件宿主 → 战斗锚点：优先取带 BossAIController 的物体，否则取根（大招同款）。</summary>
    private static Transform ExecutionAnchor(Transform t)
    {
        if (t == null) return null;
        var ai = t.GetComponentInParent<BossAIController>();
        return ai != null ? ai.transform : t.root;
    }

    // ===== 起手 =====

    private void StartExecution(Poise poise, Transform anchor)
    {
        // 消耗一次可被处决次数（次数由 Poise 持有：失衡触发 +1、失衡条回满重置 0）
        if (!poise.ConsumeExecution()) return; // 次数刚好被抢空：不起手（本次左键仍走普攻）

        isExecuting = true;
        BattleLog.Mark("EXECUTE_START", "");   // 探针：处决起手

        // 处决音效（2026-10-21 用户口径）：旧 PlayerExecution.WAV 长音禁用，
        // 改为按指定帧号播放——12f 玩家普通攻击挥刀、13f BOSS 受击、32f BOSS 受击降调、48f PlayerExecution2。
        // 具体排程在 ExecutionRoutine 进动画后启动（见 ExecutionAudioRoutine）。
        pendingExecute = false; // 待发标记随起手消费
        execPoise = poise;
        execAnchor = anchor;

        // ── ① BOSS 范围 = CharacterController 胶囊（找不到才退回受击盒几何）────────────
        // 本次改版的距离/站位全部以它为准：玩家到 BOSS 的距离 = 到胶囊表面的最短距离
        // （水平面内即"圆外一点到圆周"），站位也从它往外量。锚点只负责朝向（见 ④）。
        execAnchorPoint = FindExecutionAnchor(anchor);
        ResolveTargetBody(anchor, out execBodyCenter, out execBodyRadius);
        execBossCC = ResolveBodyCapsule(anchor);
        if (execBossCC != null)
        {
            execBodyAxis = BodyAxisFlat(execBossCC);   // 胶囊轴心（只取水平坐标）
            execBodyCr = BodyRadius(execBossCC);       // 胶囊半径
        }
        else
        {
            execBodyAxis = new Vector3(execBodyCenter.x, 0f, execBodyCenter.z);
            execBodyCr = execBodyRadius;
        }

        Vector3 flatSelf = transform.position; flatSelf.y = 0f;
        Vector3 bossToSelf = flatSelf - execBodyAxis;              // BOSS → 玩家（连线方向，水平）
        float axisDist = bossToSelf.magnitude;
        float surfaceDist = Mathf.Max(0f, axisDist - execBodyCr);  // 玩家到 BOSS 范围的最短距离

        // ── ② X_total = 处决动画最大前推量；X = 第二刀突进距离（优先上次实测，否则配置值）──────
        // 只记"向前"的最大值：动画中途后退不抵扣，所以这里只取正数。
        float animTravel = 0f;
        if (keepAnimRootMotion)
            animTravel = lastMeasuredForward > 0.1f ? lastMeasuredForward : animForwardReach;
        execAnimTravel = Mathf.Max(animTravel, 0f);
        // X_total 安全上限：实测值再离谱也不许把固定处决点推到天边（实测出现过被外部位移污染成 13m / 26m）
        if (execAnimTravel > animForwardReachMax)
        {
            Debug.LogWarning("[Execution] 动画前推实测值异常：" + execAnimTravel.ToString("0.00")
                + "m > 上限 " + animForwardReachMax.ToString("0.00") + "m → 已夹住并丢弃（上次实测被外部位移污染）");
            execAnimTravel = animForwardReachMax;
            lastMeasuredForward = 0f;   // 丢掉坏值：下一把回到配置兜底
            lastMeasuredThrust = 0f;    // X 也跟着丢弃：X 不可能大于 X_total
        }
        execLandingGap = Mathf.Max(executionLandingGap, 0f);

        // 第二刀突进距离 X：动画从后退起始帧(19f)到突刺最远点的前推量；首次用配置值，之后用上次实测。
        // 夹在 [0, min(X 上限, X_total)] 内：X 不可能比整段前推还大，也不可能为负。
        float thrust = keepAnimRootMotion
            ? (lastMeasuredThrust > 0.05f ? lastMeasuredThrust : thrustDistance)
            : 0f;
        // 第一刀额外贴近 c：加进后退距离 —— 起手瞬移点与第一刀段同步向 BOSS 拉近 c，
        // 但 26f 后退点与第二刀突刺落点完全不变（后退加大 c 正好抵消站位收近 c）。
        float extraClose = keepAnimRootMotion ? Mathf.Max(firstHitExtraClose, 0f) : 0f;
        execThrust = Mathf.Clamp(thrust + extraClose, 0f, Mathf.Min(thrustDistanceMax + extraClose, execAnimTravel));
        if (thrust > thrustDistanceMax)
            Debug.LogWarning("[Execution] 第二刀突进实测值异常：" + thrust.ToString("0.00")
                + "m > 上限 " + thrustDistanceMax.ToString("0.00") + "m → 已夹住（上次实测被污染）");

        // ── ③ 固定处决点（起手瞬移落点）：距 BOSS 范围 (X_total − X) + 落位间距 的那一点 ────────
        // 比旧版的 X_total + 落位间距 整整近了 X：动画第一刀段自己前推 (X_total − X)，
        // 19f（第一刀结束）时玩家正好落在距 BOSS 范围一个落位间距处 —— 刀尖因此够得着 CC。
        // 随后 19f→26f 后退 X 让出跑道，26f 起第二刀突进 X 又回到同一锚点（见类头 ④ 位移分段）。
        // 本次最大前推 = X_total − X（后撤抵扣 X），落点最近 = d − (X_total − X) = 半径 + 落位间距，
        // 结构上不可能冲进 BOSS 身体里。
        float approachTravel = Mathf.Max(execAnimTravel - execThrust, 0f);   // 第一刀段的动画前推量
        float standAxisDist = execBodyCr + approachTravel + execLandingGap;  // 站位到轴心的水平距离
        Vector3 lineDir = axisDist > 0.0001f
            ? bossToSelf / axisDist
            : FallbackLineDir(anchor);                                       // 站在轴心上：用 BOSS 朝向推
        Vector3 standPoint = execBodyAxis + lineDir * standAxisDist;
        standPoint.y = transform.position.y;                                 // 高度不变（贴地/CC 自己管）
        execStandPoint = standPoint;
        execMoveDistance = Vector3.Distance(flatSelf, new Vector3(standPoint.x, 0f, standPoint.z));
        execNeedApproach = execMoveDistance > 0.02f;                         // 已在固定点 ±2cm：只转向
        execFarApproach = surfaceDist > approachTravel + execLandingGap;     // 两种情况（同落点）

        // ── ④ 朝向：以 BOSS 内的 ExecutionAnchor 为准（与玩家从哪边来无关）──────────────
        execAxis = ResolveExecutionFacing(anchor, standPoint);

        // ⑤ 立刻强制转向到 BOSS（先转向 → 再位移 → 最后播动画），并记成"处决全程锁定的朝向"：
        //    朝向锁保证"处决全程面朝锚点"（方案第 4 条），同时让根运动的位移方向恒定——
        //    实测处决期间会有外部推力把玩家带偏（日志里横向偏离 + 落点绕到 BOSS 侧面插空气）。
        execLockRot = Quaternion.LookRotation(execAxis, Vector3.up);
        transform.rotation = execLockRot;
        // 外部接管转向：PlayerMove.UpdateAttackRotate 在锁定攻击期会每帧抢转向，必须一次性关掉
        if (movementProvider != null) movementProvider.CancelAttackRotate();

        // ⑥ 强力控制（DisableControl+）：禁移动/攻击/技能/大招/闪避，动画完全播完才解除
        if (guard != null)
        {
            if (guard.IsGuardActive) guard.NotifyAttackBreak(); // 格挡中处决：打断格挡
            guard.DisableControlPlus();
        }
        if (movementProvider != null)
        {
            movementProvider.SetAttackLock(true); // 双保险：位移锁
            movementProvider.ResetMoveSpeed();    // 清残留移动速度，防漂移
        }

        // ⑦ BOSS 冻结 + 失衡条冻结（与玩家大招完全相同的压制口径）。
        // 不做穿体：站位一律落在目标身体表面之外，本来就不重叠；开穿体反而会在结束时
        // 触发"分离逻辑"把 BOSS 瞬移弹开（且会把玩家本已正确的位置再判定一次）。
        execBossAI = ResolveBossAI(anchor);
        if (execBossAI != null)
        {
            execBossAI.SuppressAI();
        }
        else if (poise != null)
        {
            poise.PauseImbalanceCountdown(); // 无 AI 的普通实体：至少冻结失衡条
        }

        // ⑧ 演出期碰撞解耦：位移终点贴到 BOSS 身体外沿，仍要停掉角色互推（软墙兜底时才不会被顶出去）
        BeginPassThrough(anchor);

        // ⑨ Root Motion 开关 + 软墙：原地模式关掉动画自带的位移；软墙保证任何配置误差都不穿模/穿过 BOSS
        animRootMotionPrev = animator.applyRootMotion;
        if (!keepAnimRootMotion) animator.applyRootMotion = false;
        clampHit = false;
        clampHitAtAnchor = false;
        clampAxis = execBodyAxis;
        execAxisFlat = new Vector3(execAxis.x, 0f, execAxis.z);
        execSideFlat = Vector3.Cross(Vector3.up, execAxisFlat);   // 横向诊断基准
        fwdPeakUnclamped = 0f;
        execRawForward = 0f;
        execLatMax = 0f;
        execExternalForward = 0f;
        lineClampHit = false;
        measureActive = false;                    // 位移到固定处决点那段不算"动画前推量"
        lastLockPos = transform.position;
        bossReleased = false;                     // 提前解冻 BOSS（bossReleaseFrame）
        execDamageApplied = false;                // 处决伤害契约：本次演出只结算一次
        execDamageNt = 1f;                        // 进处决状态后按 clip 帧率换算
        execDamageDealt = 0;
        camReturnStarted = false;                 // 特写回拉（closeupReturnFrame → controlReleaseFrame）
        camReturnDone = false;
        bossReleaseNt = 1f;                       // 进处决状态后按 clip 帧率换算（拿不到 clip 信息就退到交还帧兜底）
        camReturnNt = 1f;
        retreatStartNt = 1f;                      // 后退窗口（retreatStartFrame → retreatEndFrame）归一化时间
        retreatEndNt = 1f;
        retreatMarked = false;                    // 后退起始帧前推量的实测标记
        retreatEndLogged = false;
        fwdAtRetreatStart = 0f;
        // 生效软墙 = max(胶囊半径 + minGapFromBody, 受击盒半径 + 0.2)：玩家根节点永远进不了 BOSS 身体圆柱
        wallFromAxis = Mathf.Max(execBodyCr + Mathf.Max(minGapFromBody, 0f), execBodyRadius + 0.2f);
        // 轨迹锁上限 = 站位到软墙之间的余量（再往前就该被墙挡了）
        lineMaxForward = Mathf.Max(standAxisDist - wallFromAxis, 0f);
        clampActive = keepAnimRootMotion && wallFromAxis > 0.01f;

        CreateCloseupCamera();
        StartCoroutine(ExecutionRoutine());
        if (execAnchorPoint != null && debugLog)
        {
            // 锚点自检：只取水平方向，高度不参与朝向（摆不准高度也没关系）；
            // 但锚点若离身体中心太远，多半是摆到 BOSS 体外了，提示一下
            float ancFlat = Vector3.Distance(
                new Vector3(execAnchorPoint.position.x, 0f, execAnchorPoint.position.z),
                new Vector3(execBodyCenter.x, 0f, execBodyCenter.z));
            if (ancFlat > execBodyRadius + 0.5f)
                Debug.LogWarning("[Execution] 朝向锚点 " + executionAnchorName + " 距身体中心 "
                    + ancFlat.ToString("0.00") + "m（身体半径 " + execBodyRadius.ToString("0.00")
                    + "m），可能摆到 BOSS 体外了；锚点只取水平方向（高度不参与朝向）");
        }
        if (debugLog)
            Debug.Log("[Execution] 处决起手 → " + anchor.name
                + "（BOSS 范围 = " + (execBossCC != null
                    ? "CharacterController 胶囊：半径 " + execBodyCr.ToString("0.00") + "m / 高 "
                      + execBossCC.height.ToString("0.00") + "m，轴心 " + FlatStr(execBodyAxis)
                    : "无 CharacterController → 退回受击盒几何：半径 " + execBodyCr.ToString("0.00")
                      + "m，轴心 " + FlatStr(execBodyAxis))
                + (execBossCC != null && execBodyCr < execBodyRadius - 0.15f
                    ? "（比受击盒半径 " + execBodyRadius.ToString("0.00") + "m 瘦，玩家会更贴近可见身体）" : "")
                + "）"
                + "｜玩家距 BOSS 范围 " + surfaceDist.ToString("0.00") + "m " + (execFarApproach ? ">" : "≤")
                + " 固定处决点 " + (approachTravel + execLandingGap).ToString("0.00") + "m（(X_total "
                + execAnimTravel.ToString("0.00") + (lastMeasuredForward > 0.1f ? " 上次实测" : " 配置值")
                + " − X " + execThrust.ToString("0.00") + (lastMeasuredThrust > 0.05f ? " 上次实测" : " 配置值")
                + ") + 落位间距 " + execLandingGap.ToString("0.00") + "）⇒ "
                + (execFarApproach ? "远：高速位移到固定处决点" : "近：强制矫正到固定处决点")
                + "｜位移分段：第一刀段前推 " + approachTravel.ToString("0.00") + "m，"
                + retreatStartFrame.ToString("0") + "f→" + retreatEndFrame.ToString("0") + "f 后撤 X "
                + execThrust.ToString("0.00") + "m（含第一刀额外贴近 " + extraClose.ToString("0.00") + "m），"
                + "第二刀突进回到距 BOSS 范围 " + execLandingGap.ToString("0.00") + "m 的处决锚点"
                + "｜需位移 " + execMoveDistance.ToString("0.00") + "m：玩家 " + FlatStr(transform.position)
                + " → 固定处决点 " + FlatStr(execStandPoint)
                + "；朝向 " + (execAnchorPoint != null
                    ? (executionAnchorUseRotation ? "锚点 forward：" : "锚点 ") + executionAnchorName
                      + " " + execAnchorPoint.position.ToString("F2")
                    : "自动身体中心")
                + "；剩余可处决次数 " + poise.ExecutableCount + "）");
    }

    /// <summary>
    /// 演出期碰撞解耦：玩家落点贴着 BOSS 身体外沿（表面外一个落位间距），必须停掉一切会把人推开的
    /// 碰撞源，否则 CharacterController 的去穿透会把玩家顶离固定处决点。
    /// 与 BOSS 突刺/大招的穿体不同：这里**只关"会推人"的东西**（玩家 CharacterBlocker、
    /// BOSS 身上名为 BlockerCapsule 的实体胶囊、玩家 CC × BOSS 碰撞体），结束原样恢复，
    /// 不做任何"分离位移"（那会把 BOSS 瞬移弹开）。
    /// </summary>
    private void BeginPassThrough(Transform anchor)
    {
        passThroughAnchor = anchor;
        if (playerBlockerRef == null) playerBlockerRef = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (playerBlockerRef != null)
        {
            // 记原值再关（2026-10-22）：原实现收尾硬写 true，会把别的系统（突刺穿体/吸附/大招）
            // 关掉的状态顶掉，导致「CC 还关着、Blocker 已被打开」这种半还原的混合态。
            playerBlockerWasEnabled = playerBlockerRef.enabled;
            playerBlockerRef.enabled = false;
        }
        if (playerCCRef == null) playerCCRef = GetComponent<CharacterController>();

        hiddenCapsules.Clear();
        ignoredPairs.Clear();
        if (anchor == null) return;

        foreach (var t in anchor.GetComponentsInChildren<Transform>(true))
        {
            if (t == null || t.name != "BlockerCapsule" || !t.gameObject.activeSelf) continue;
            t.gameObject.SetActive(false);
            hiddenCapsules.Add(t.gameObject);
        }

        if (playerCCRef == null) return;
        foreach (var c in anchor.GetComponentsInChildren<Collider>(true))
        {
            if (c == null || !c.enabled) continue;
            Physics.IgnoreCollision(playerCCRef, c, true);
            ignoredPairs.Add(c);
        }
    }

    /// <summary>恢复演出期的碰撞解耦（原样还原，不移位任何角色）。</summary>
    private void EndPassThrough()
    {
        if (playerCCRef != null)
        {
            foreach (var c in ignoredPairs)
                if (c != null) Physics.IgnoreCollision(playerCCRef, c, false);
        }
        ignoredPairs.Clear();

        foreach (var go in hiddenCapsules)
            if (go != null) go.SetActive(true);
        hiddenCapsules.Clear();

        // 重新启用 BOSS 的 BlockerCapsule 会丢「BOSS CC × 自己胶囊」的 IgnoreCollision 对；
        // 不立刻补回，下一帧 CC.Move 的 overlap recovery 会把 BOSS 顶上天（2026-10-23 实机）。
        if (passThroughAnchor != null)
            Script.Base.Hitbox.CharacterBlocker.RestoreSelfIgnore(passThroughAnchor.gameObject);
        passThroughAnchor = null;

        if (playerBlockerRef != null) playerBlockerRef.enabled = playerBlockerWasEnabled;
    }

    /// <summary>
    /// 处决演出期硬约束（LateUpdate —— 跑在 Animator 应用根运动之后）：
    /// ① 朝向锁：每帧重申"面朝锚点"，丢掉 clip 的根旋转；
    /// ② 位置锁（动画驱动）：演出期的 XZ 位置【完全】由"动画自身的前进量"决定 ——
    ///    位置 = 固定处决点 + 朝向 × clamp(累计动画前进量, 0, 撞软墙之前)。
    ///    动画前进量 = Animator.deltaPosition（世界空间）× 锁定朝向 的投影，于是：
    ///    · 别的脚本/物理在处决期间推玩家（实测出现过 5~13m/s 的额外前推）→ 被位置锁整体抵消；
    ///    · clip 的横向分量、根旋转带偏、外部侧推全部消失，落点只由 X 决定。
    /// ③ 软墙：最后一道防穿模保险（撞到 BOSS 身体圆柱之前就停）。
    /// </summary>
    private void LateUpdate()
    {
        if (!clampActive) return;
        Vector3 pos = transform.position;

        // ① 朝向锁：处决全程面朝锚点方向
        transform.rotation = execLockRot;

        if (measureActive && animator != null)
        {
            // ② 本帧"动画自身"的前进量。注意 Animator.deltaPosition 是【世界空间】的根位移
            //    （实测：ΣdeltaPosition = 世界位移；乘 transform.rotation 反而会算错），
            //    所以直接投影到锁定朝向上 = 动画本帧往前推了多少，与外部脚本/物理无关。
            float animStep = Vector3.Dot(animator.deltaPosition, execAxisFlat);
            execRawForward += animStep;
            // 自适应 X_total：记录【软墙截断前】的累计前推峰值（动画中途后退不抵扣，只认最大值）
            if (execRawForward > fwdPeakUnclamped) fwdPeakUnclamped = execRawForward;

            // 诊断：本帧"实际发生的前进量 − 动画前进量" = 外部（脚本/物理）额外推的量
            float rawStep = Vector3.Dot(pos - lastLockPos, execAxisFlat);
            execExternalForward += rawStep - animStep;

            // 诊断：横向偏离峰值（正常≈0；>0.1m 说明处决期间有外部东西在侧推玩家）
            float lat = Mathf.Abs(Vector3.Dot(pos - execStandPoint, execSideFlat));
            if (lat > execLatMax) execLatMax = lat;

            // 位置锁：位置 = 固定处决点 + 朝向 × ( 动画累计前推 − 后撤量 )（横向归零 + 夹在撞软墙之前）
            // 后撤量：19f→26f 沿处决朝向后退 X（让出第二刀突刺跑道），26f 之后保持 X；
            // 第二刀按动画自身前推突进 X，正好走回同一落点（见 RetreatOffset / 类头 ④）。
            float retreat = RetreatOffset();
            float fwd = execRawForward - retreat;
            if (fwd < -execThrust) fwd = -execThrust;   // 后撤最多到 X：不许比后退点更靠后
            if (fwd > lineMaxForward) { fwd = lineMaxForward; lineClampHit = true; }
            transform.position = new Vector3(
                execStandPoint.x + execAxisFlat.x * fwd, pos.y,
                execStandPoint.z + execAxisFlat.z * fwd);
            pos = transform.position;
        }

        // ③ 软墙：玩家根节点不许进入 BOSS 范围 wallFromAxis 之内（= 不许进 BOSS 身体圆柱 → 不穿模）
        float dx = pos.x - clampAxis.x;
        float dz = pos.z - clampAxis.z;
        float dist = Mathf.Sqrt(dx * dx + dz * dz);
        if (dist < wallFromAxis && dist >= 0.0001f)
        {
            transform.position = new Vector3(
                clampAxis.x + dx / dist * wallFromAxis, pos.y,
                clampAxis.z + dz / dist * wallFromAxis);
            clampHit = true;
            // 后退已经走完（26f 之后）还撞墙 → 第二刀锚点被挡，才是真的 X/落位间距偏小；
            // 第一刀段（19f 前）撞墙是 firstHitExtraClose 主动拉近的正常结果。
            if (RetreatOffset() >= execThrust - 0.0001f) clampHitAtAnchor = true;
        }

        lastLockPos = transform.position;
    }

    /// <summary>
    /// 第二刀前的后撤量：0（retreatStartFrame 之前）→ 沿处决朝向 SmoothStep 增长到 X（retreatEndFrame 之后保持）。
    /// 用动画自己的归一化时间（不是墙钟）：卡肉/变速时后撤与动画同步，绝不错位。
    /// </summary>
    private float RetreatOffset()
    {
        if (execThrust <= 0.001f || animator == null) return 0f;
        var st = animator.GetCurrentAnimatorStateInfo(0);
        if (st.shortNameHash != execStateHash) return 0f;   // 还没进/已离开处决状态：本帧不后撤（防起手段跳一下）
        float nt = st.normalizedTime;
        if (nt <= retreatStartNt) return 0f;
        if (nt >= retreatEndNt) return execThrust;
        float k = Mathf.InverseLerp(retreatStartNt, retreatEndNt, nt);
        return execThrust * Mathf.SmoothStep(0f, 1f, k);
    }

    /// <summary>水平坐标短串（诊断日志用）。</summary>
    private static string FlatStr(Vector3 v) => "(" + v.x.ToString("0.00") + ", " + v.z.ToString("0.00") + ")";

    /// <summary>
    /// 解析目标"身体"参考（受击盒口径）：身体中心（特写焦点/锚点自检用）与水平半径。
    /// 取目标层级内 Hurtbox 层碰撞体的合并包围盒（水平中心 + 水平半径），而不是根节点——
    /// BOSS 根往往只在脚下或背侧，按根算必然判错。
    /// 注意：距离/站位口径以 CharacterController 胶囊为准（见 ResolveBodyCapsule）；
    /// 本函数的半径只用于软墙兜底与日志，找不到 Hurtbox 时退回根节点 + 默认身高中心。
    /// </summary>
    private void ResolveTargetBody(Transform anchor, out Vector3 center, out float radius)
    {
        center = anchor != null ? anchor.position + Vector3.up * 0.9f : transform.position;
        radius = 0.5f;
        if (anchor == null) return;

        // ① 人形骨骼髋部 = 身体中心轴（最稳：与受击盒胖瘦/偏心无关）
        var anim = anchor.GetComponentInChildren<Animator>();
        if (anim != null && anim.isHuman)
        {
            var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
            if (hips != null)
                center = new Vector3(hips.position.x, anchor.position.y, hips.position.z);
        }

        // ② 受击盒合并包围盒（髋骨不可用时当中枢；半径只用于日志与兜底）
        int hurtLayer = LayerMask.NameToLayer("Hurtbox");
        bool has = false;
        Bounds bounds = default;
        foreach (var c in anchor.GetComponentsInChildren<Collider>(true))
        {
            if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
            if (c is CharacterController) continue;                          // 根上的脚底胶囊不算身体
            if (hurtLayer >= 0 && c.gameObject.layer != hurtLayer) continue;  // 只认受击盒（排除攻击盒）
            if (!has) { bounds = c.bounds; has = true; }
            else bounds.Encapsulate(c.bounds);
        }
        if (!has) return;

        radius = Mathf.Clamp(Mathf.Max(bounds.extents.x, bounds.extents.z), 0.2f, Mathf.Max(bodyRadiusMax, 0.2f));
        if (anim == null || !anim.isHuman || anim.GetBoneTransform(HumanBodyBones.Hips) == null)
            center = new Vector3(bounds.center.x, anchor.position.y, bounds.center.z);
    }

    // ===== BOSS 范围（CharacterController 胶囊）与处决朝向 =====

    /// <summary>
    /// 找 BOSS 绑定的 CharacterController —— 本次改版口径里的"BOSS 模型范围"。
    /// 顺序：锚点自身 → 父级 → 子级（本作 BOSS 的 CC 挂在模型根上）。
    /// 兜底排除玩家自己的胶囊：万一层级串了，宁可退回受击盒几何，也不能把玩家当成 BOSS 范围。
    /// </summary>
    private CharacterController ResolveBodyCapsule(Transform anchor)
    {
        if (anchor == null) return null;
        var cc = anchor.GetComponent<CharacterController>();
        if (cc == null) cc = anchor.GetComponentInParent<CharacterController>();
        if (cc == null) cc = anchor.GetComponentInChildren<CharacterController>(true);
        if (cc != null && (cc.transform == transform || cc.transform.IsChildOf(transform))) return null;
        return cc;
    }

    /// <summary>
    /// 胶囊轴心（只取水平坐标：距离/站位/软墙都在水平面内算，高度不参与）。
    /// 注意：BOSS 的 CharacterController 在本作是【被 AI 动态禁用】的，禁用时 cc.bounds 会退化成
    /// 零点（实测日志"半径 0.00m"就是这样来的）——所以退化时改用 cc.center 走 transform 变换兜底。
    /// </summary>
    private static Vector3 BodyAxisFlat(CharacterController cc)
    {
        Vector3 c = cc.bounds.center;
        if (c.sqrMagnitude < 0.0001f) c = cc.transform.TransformPoint(cc.center);   // CC 禁用/包围盒退化
        c.y = 0f;
        return c;
    }

    /// <summary>
    /// 胶囊的水平世界半径。优先用世界包围盒；CC 被禁用导致包围盒退化（0）时，
    /// 退回【局部半径 × 世界缩放】——本作 BOSS 模型 1.4 倍缩放 → 0.3 × 1.4 = 0.42m，与启用时一致。
    /// </summary>
    private static float BodyRadius(CharacterController cc)
    {
        Vector3 e = cc.bounds.extents;
        float r = Mathf.Max(e.x, e.z);
        if (r < 0.001f)
        {
            Vector3 s = cc.transform.lossyScale;
            r = cc.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
        }
        return r;
    }

    /// <summary>
    /// 玩家位置 → BOSS 范围（CharacterController 胶囊）的【最短距离】：
    /// 水平面内就是"圆外一点到圆周" = |玩家 − 轴心| − 半径（进到圆内按 0 算）。
    /// </summary>
    private static float BodySurfaceDistance(CharacterController cc, Vector3 worldPos)
    {
        if (cc == null) return -1f;
        Vector3 axis = BodyAxisFlat(cc);
        float dx = worldPos.x - axis.x;
        float dz = worldPos.z - axis.z;
        return Mathf.Max(0f, Mathf.Sqrt(dx * dx + dz * dz) - BodyRadius(cc));
    }

    /// <summary>连线方向退化（玩家几乎站在 BOSS 轴心上）时的兜底：用 BOSS 朝向推"玩家在哪一侧"。</summary>
    private Vector3 FallbackLineDir(Transform anchor)
    {
        Vector3 d = -ExecAxisFromBossFacing(anchor);   // 该函数给的是"玩家 → BOSS"，取反 = "BOSS → 玩家"
        d.y = 0f;
        if (d.sqrMagnitude < 0.0001f) d = Vector3.forward;
        return d.normalized;
    }

    /// <summary>
    /// 处决朝向：一律以 BOSS 内的 ExecutionAnchor 为准（与"玩家从哪边来"无关）。
    /// 默认 = 站位点 → 锚点 的水平方向（玩家面朝锚点：动画前冲方向恒指向锚点，落点稳定）；
    /// 勾了 executionAnchorUseRotation 则改用锚点自身的 forward（朝向完全由锚点的旋转决定）。
    /// 锚点缺失 → 站位点 → 自动身体中心；再退化 → 用 BOSS 朝向推"玩家在正面还是背面"。
    /// </summary>
    private Vector3 ResolveExecutionFacing(Transform anchor, Vector3 standPoint)
    {
        Vector3 faceDir = Vector3.zero;
        Vector3 from = standPoint; from.y = 0f;

        if (execAnchorPoint != null)
        {
            if (executionAnchorUseRotation)
            {
                faceDir = execAnchorPoint.forward;
                faceDir.y = 0f;
            }
            if (faceDir.sqrMagnitude < 0.0001f)
            {
                Vector3 to = execAnchorPoint.position; to.y = 0f;
                faceDir = to - from;
                faceDir.y = 0f;
            }
        }
        if (faceDir.sqrMagnitude < 0.0001f)
        {
            Vector3 to = execBodyCenter; to.y = 0f;
            faceDir = to - from;
            faceDir.y = 0f;
        }
        if (faceDir.sqrMagnitude < 0.0001f) faceDir = ExecAxisFromBossFacing(anchor);
        if (faceDir.sqrMagnitude < 0.0001f) faceDir = Vector3.forward;
        return faceDir.normalized;
    }

    /// <summary>
    /// 找 BOSS 体内的处决【朝向】锚点（按名查找，含未激活子物体）。找不到返回 null，退回自动身体中心。
    /// </summary>
    private Transform FindExecutionAnchor(Transform anchor)
    {
        if (anchor == null || string.IsNullOrEmpty(executionAnchorName)) return null;
        foreach (var t in anchor.GetComponentsInChildren<Transform>(true))
            if (t != null && t.name == executionAnchorName) return t;
        return null;
    }

    /// <summary>
    /// 方向退化时的兜底：用 BOSS 朝向判断玩家在其正面还是背面，返回"玩家 → BOSS"方向
    /// （玩家在正面 → -BOSS前向；在背面 → +BOSS前向）。处决朝向与站位连线都用它兜底，
    /// 保证不会摆反到 BOSS 背后。
    /// </summary>
    private Vector3 ExecAxisFromBossFacing(Transform anchor)
    {
        Vector3 fwd = anchor != null ? anchor.forward : Vector3.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude < 0.0001f) fwd = Vector3.forward;
        fwd.Normalize();
        Vector3 playerSide = anchor != null ? transform.position - anchor.position : Vector3.zero;
        playerSide.y = 0f;
        // 玩家在 BOSS 正面（同向）→ 玩家→BOSS 指向 BOSS 背后；背面（反向）→ 指向 BOSS 正面
        return Vector3.Dot(playerSide, fwd) >= 0f ? -fwd : fwd;
    }

    private static BossAIController ResolveBossAI(Transform anchor)
    {
        if (anchor == null) return null;
        var ai = anchor.GetComponent<BossAIController>();
        if (ai == null) ai = anchor.GetComponentInParent<BossAIController>();
        if (ai == null) ai = anchor.root.GetComponent<BossAIController>();
        if (ai == null) ai = anchor.root.GetComponentInChildren<BossAIController>(true);
        return ai;
    }

    // ===== 处决伤害契约（新增机制：处决 = 收尾段的伤害主体）=====

    /// <summary>
    /// 处决伤害契约的唯一计算点（纯函数，便于脚本化验证）：输入凌然加成，输出本次处决伤害。
    /// 契约（固定伤害，两处可配：Inspector 的「处决伤害契约」Header / Config/PlayerConfig.xlsx PlayerAttack 表）：
    ///   1) 基数 = executeDamage（表键=字段名 executeDamage，表值优先、Inspector 兜底）；
    ///   2) 战意凌然（will ≥ 100）固定乘 (1 + burstAttackBuff/100)，与大招伤害同一口径
    ///      ——只判"过没过凌然线"，不按战意多少再做线性缩放（2026-10-16 起，原战意档 executeWillScaleMin/Range 已删除）；
    ///   3) 结果四舍五入、下限 0（固定伤害基数，没有比例/斩杀线/保底这些派生量）。
    /// 注意：真正落地走 Health.TakeDamage，而处决只发生在失衡窗口内，失衡易伤（BossBase
    /// imbalanceVulnMultiplier，现为 1.5）会再乘一次 ⇒ 实伤 = 本函数结果 × 1.5。这是既有规则，不在此重复计算。
    /// </summary>
    public int ComputeExecutionDamage(float burstBuffPercent)
    {
        float dmg = Mathf.Max(0f, executeDamage);
        if (burstBuffPercent > 0f) dmg *= 1f + burstBuffPercent / 100f;
        return Mathf.Max(0, Mathf.RoundToInt(dmg));
    }

    /// <summary>
    /// 处决伤害落地（唯一伤害出口，不走 Hitbox/动画伤害帧）：按契约把伤害打到被处决目标身上。
    /// 结算路径 = IDamageable.TakeDamage（与大招收尾同款）⇒ 自动吃失衡易伤、自动走 BOSS 死亡终局守卫
    /// （压制期死亡由 ReleaseSuppressionCore 的死亡闸门接管，不会"复活继续战斗"）。
    /// </summary>
    private void ApplyExecutionDamage()
    {
        Transform target = execAnchor;
        if (target == null)
        {
            Debug.LogWarning("[Execution] 处决伤害结算时目标已为空，本次不掉血");
            return;
        }

        var damageable = target.GetComponentInChildren<Script.Base.Interface.Battle.IDamageable>();
        var health = target.GetComponentInChildren<Health>();
        if (damageable == null && health == null)
        {
            Debug.LogWarning("[Execution] 处决伤害契约：目标 " + target.name + " 既无 IDamageable 也无 Health，本次不掉血");
            return;
        }

        // 战意凌然（will≥100）固定加成：与大招伤害同一口径（读 PlayerBattleWill 表的 burstAttackBuff）。
        // 只判"过没过凌然线"，不按战意比例线性缩放——处决是固定值，另只吃 Health 层的失衡易伤。
        var will = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>();
        bool burst = will != null && will.CanBurst();
        float burstBuff = burst ? will.burstAttackBuff : 0f;

        int dmg = ComputeExecutionDamage(burstBuff);
        execDamageDealt = dmg;
        int curHp = health != null ? health.GetCurrentHealth() : 0;   // 仅日志用

        string via;
        if (damageable != null)
        {
            bool ok = damageable.TakeDamage(dmg);
            via = "IDamageable.TakeDamage 返回 " + ok;
        }
        else
        {
            target.SendMessage("TakeDamage", dmg, SendMessageOptions.DontRequireReceiver);
            via = "SendMessage(TakeDamage) 兜底";
        }

        // 处决回意：大伤害落地后回一大截战意（字段名匹配 PlayerAttack 表 executeWillRestore）。
        // 数值方案的衔接点：靠它让"处决后 ≤7 秒攒满 200%"成立（战意不满时才有意义，AddWill 自带上限钳制）。
        if (will != null && executeWillRestore > 0f) will.AddWill(executeWillRestore);

        if (debugLog)
            Debug.Log("[Execution] 处决伤害结算（第 " + executeDamageFrame.ToString("0") + "f）：目标 " + target.name
                + " 固定伤害 " + dmg + "（executeDamage " + executeDamage.ToString("0.##")
                + " × 凌然 " + (burst ? (1f + burstBuff / 100f).ToString("0.00") : "未触发(×1.00)")
                + "，战意 " + (will != null ? will.GetCurrentWill().ToString("0") + "/" + will.GetMaxWill().ToString("0") : "无组件")
                + "；失衡窗口内还会计入失衡易伤）｜" + via + "，结算前血量 " + curHp
                + (health != null ? "，结算后血量 " + health.GetCurrentHealth() : "")
                + "，回意 " + executeWillRestore);
    }

    // ===== 演出编排 =====

    /// <summary>
    /// 处决音效排程（2026-10-21 用户指定帧号，30fps clip）：
    /// 12f = 玩家普通攻击挥刀音；13f = BOSS 受击音原调；
    /// 32f = BOSS 受击音降调；48f = PlayerExecution2 拔出。
    /// 全程用「动画倍速 × Time.deltaTime」推进，卡肉/慢放时与动作同步；换 clip 只改帧号。
    /// </summary>
    private IEnumerator ExecutionAudioRoutine()
    {
        var audio = Script.Audio.AudioManager.Get();
        if (audio == null || animator == null) yield break;

        // 等状态真正切到处决 clip（ExecutionRoutine 已 Play，但状态机可能晚一帧）
        float wait = 0f;
        while (wait < 0.5f && animator.GetCurrentAnimatorStateInfo(0).shortNameHash != execStateHash)
        {
            wait += Time.deltaTime;
            yield return null;
        }

        float fps = 30f;
        var clips = animator.GetCurrentAnimatorClipInfo(0);
        if (clips != null && clips.Length > 0 && clips[0].clip != null)
            fps = clips[0].clip.frameRate > 0.01f ? clips[0].clip.frameRate : 30f;

        float swingAt = Mathf.Max(0f, executionSwingSoundFrame / fps);
        float hitAt = Mathf.Max(0f, executionHitSoundFrame / fps);
        float hitLowAt = Mathf.Max(0f, executionHitLowSoundFrame / fps);
        float pulloutAt = Mathf.Max(0f, executionPulloutSoundFrame / fps);

        if (debugLog)
            Debug.Log("[Execution] 处决音效排程：挥刀 " + swingAt.ToString("0.00") + "s（"
                + executionSwingSoundFrame.ToString("0") + "f）｜受击 " + hitAt.ToString("0.00") + "s（"
                + executionHitSoundFrame.ToString("0") + "f）｜降调受击 " + hitLowAt.ToString("0.00") + "s（"
                + executionHitLowSoundFrame.ToString("0") + "f）｜拔出 " + pulloutAt.ToString("0.00") + "s（"
                + executionPulloutSoundFrame.ToString("0") + "f，PlayerExecution2）");

        float elapsed = 0f;
        while (elapsed < swingAt) { elapsed += Time.deltaTime * Mathf.Max(0f, animator.speed); yield return null; }
        audio.PlayExecutionSwing();

        while (elapsed < hitAt) { elapsed += Time.deltaTime * Mathf.Max(0f, animator.speed); yield return null; }
        audio.PlayExecutionHit();

        while (elapsed < hitLowAt) { elapsed += Time.deltaTime * Mathf.Max(0f, animator.speed); yield return null; }
        audio.PlayExecutionHitLow();

        while (elapsed < pulloutAt) { elapsed += Time.deltaTime * Mathf.Max(0f, animator.speed); yield return null; }
        audio.PlayExecutionPullout();

        executionAudioRoutine = null;
    }

    private IEnumerator ExecutionRoutine()
    {
        // ===== 阶段 1：处决起手定格（动画第 0 帧）+ 位移到固定处决点 =====
        animator.Play(execStateHash, 0, 0f);
        animator.speed = 0f;  // 起手段定格在处决第 0 帧（PlayerAttack 攻速写入已让位）
        yield return null;    // Play 下一帧生效

        float t = 0f;
        float camT = 0f;      // 特写并入进度（跨阶段累计，贴脸时没有位移段也不跳变）
        if (execNeedApproach)
        {
            Vector3 from = transform.position;
            while (t < approachDuration)
            {
                t += Time.deltaTime;
                camT += Time.deltaTime;
                float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / Mathf.Max(approachDuration, 0.0001f)));
                transform.position = Vector3.Lerp(from, execStandPoint, k);
                TickCloseupCamera(Mathf.Clamp01(camT / Mathf.Max(closeupBlendIn, 0.0001f)));
                yield return null;
            }
            transform.position = execStandPoint; // 精确到位：固定处决点（距 BOSS 范围 X + 落位间距）
        }
        else
        {
            // 已在固定处决点上（±2cm）：不位移，原地转向直接起手
            transform.position = execStandPoint;
            camT += Time.deltaTime;
            TickCloseupCamera(Mathf.Clamp01(camT / Mathf.Max(closeupBlendIn, 0.0001f)));
            if (debugLog) Debug.Log("[Execution] 已在固定处决点上（需位移 ≤ 0.02m）：只转向，直接处决");
        }

        // ===== 阶段 2：播放处决动画（无伤害帧，纯演出），播到 controlReleaseFrame 帧即交还控制 =====
        animator.speed = 1f;
        // 处决音效：从这里开始按用户指定帧号排程（12f 挥刀 / 13f 受击 / 32f 降调受击 / 48f 拔出）
        if (executionAudioRoutine != null) StopCoroutine(executionAudioRoutine);
        executionAudioRoutine = StartCoroutine(ExecutionAudioRoutine());
        measureActive = true;          // 从这一刻开始统计"动画本来会把玩家往前推多远"
        execRawForward = 0f;
        execExternalForward = 0f;
        lastLockPos = transform.position;
        float safety = 0f;
        float playTime = 0f;      // 动画实际播放时长（诊断）
        float stateWait = 0f;     // 等 Play 生效的容忍窗口
        float releaseNt = 1f;     // 交还控制点的归一化时间（进处决状态后按 clip 帧率换算）
        bool releaseNtResolved = false;
        float fwdPeak = 0f;       // 位置法测得的前向位移峰值（受软墙影响，用于对照）
        float fwdAtRelease = 0f;  // 交还帧时的前向位移
        float fwdTrue = 0f;       // 根位移增量累加的真实前推量（不受软墙影响 → 自适应用这个）
        Vector3 flatAxis = new Vector3(execAxis.x, 0f, execAxis.z);
        bool aborted = false;
        int lastHash = 0;         // 中断时实际所在状态（诊断）
        while (true)
        {
            if (animator == null) break;
            var st = animator.GetCurrentAnimatorStateInfo(0);
            lastHash = st.shortNameHash;
            if (st.shortNameHash != execStateHash)
            {
                // Play 生效可能滞后（起手段把 animator.speed 压过 0，状态机当帧可能还没切过去）：
                // 先给一小段容忍窗口，避免"镜头拉进来了却什么都没播"的静默中止
                if (stateWait < 1f) { stateWait += Time.deltaTime; yield return null; continue; }
                aborted = true;
                break; // 确实被受击/死亡等接管：立即收尾（锁不泄漏）
            }
            // 卡肉恢复会把 speed 写回它冻结前抓到的值——若恰好抓到起手段的 0，动画将永远走不动：
            // 非冻结状态下强制重申 1 倍速
            if (!(HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) && animator.speed <= 0.001f)
                animator.speed = 1f;
            if (!releaseNtResolved)
            {
                // 交还控制点 = 处决动画第 controlReleaseFrame 帧（30fps clip → 60f = 2.0s）：
                // 用 clip 自己的帧率与时长换算成归一化时间，换 clip 不用改代码
                releaseNtResolved = true;
                var clips = animator.GetCurrentAnimatorClipInfo(0);
                if (clips != null && clips.Length > 0 && clips[0].clip != null)
                {
                    var clip = clips[0].clip;
                    float fps = clip.frameRate > 0.01f ? clip.frameRate : 30f;
                    float len = Mathf.Max(clip.length, 0.01f);
                    releaseNt = Mathf.Clamp01((controlReleaseFrame / fps) / len);
                    bossReleaseNt = Mathf.Clamp01((bossReleaseFrame / fps) / len);
                    camReturnNt = Mathf.Clamp01((closeupReturnFrame / fps) / len);
                    retreatStartNt = Mathf.Clamp01((retreatStartFrame / fps) / len);
                    retreatEndNt = Mathf.Clamp01((retreatEndFrame / fps) / len);
                    if (retreatEndNt <= retreatStartNt)
                        retreatEndNt = Mathf.Min(retreatStartNt + 0.001f, 1f);
                    // 处决伤害结算帧（第 45f 之类）：只允许落在交还帧之前（结算必须在交还控制/结束演出之前）
                    execDamageNt = Mathf.Clamp01((executeDamageFrame / fps) / len);
                    if (execDamageNt > releaseNt) execDamageNt = releaseNt;
                }
            }
            // ===== 处决伤害结算（executeDamageFrame，默认 45f）：=====
            // 新契约的落点：处决不再是 0 伤害纯演出。先按帧把伤害打出去（走 IDamageable.TakeDamage），
            // 再在 bossReleaseFrame(47f) 解冻 BOSS 播受击/倒地——掉血与受击表现同一拍，且伤害必在交还控制前发生。
            if (!execDamageApplied && st.normalizedTime >= execDamageNt)
            {
                execDamageApplied = true;
                ApplyExecutionDamage();
            }
            // ===== 提前解冻 BOSS（bossReleaseFrame，默认 47f）：解冻 + 立刻播受击 + 失衡条倒计时恢复 =====
            // 这一步原来是拖到交还帧才做的，现在提前 13 帧，让 BOSS 的受击表现和玩家最后一段动作同时发生。
            if (!bossReleased && st.normalizedTime >= bossReleaseNt)
            {
                bossReleased = true;
                Vector3 hitFrom = transform.position;   // 受击方向仍按玩家此刻方位判定（正面/背后）
                if (execBossAI != null) execBossAI.ReleaseSuppressionWithHitFrom(hitFrom);
                else if (execPoise != null) execPoise.ResumeImbalanceCountdown();
                if (debugLog)
                    Debug.Log("[Execution] 处决动画到 " + bossReleaseFrame.ToString("0") + "f：解除 BOSS 压制"
                        + "（Animator 恢复 + 立刻播受击 + 失衡条倒计时恢复）");
            }
            // 实测后退起始帧的动画前推量：X = 突刺最远点前推 − 后退起始帧前推（下一次自适应）
            if (!retreatMarked && st.normalizedTime >= retreatStartNt)
            {
                retreatMarked = true;
                fwdAtRetreatStart = execRawForward;
                if (debugLog)
                {
                    // 第一刀段最前点（19f）：玩家根节点距 BOSS 范围的实际距离（含软墙钳制）——
                    // 刀尖够不到处决标记点就看这个数，调 firstHitExtraClose；
                    // 若它卡住不再变小，说明被软墙（minGapFromBody，默认 0.85）挡住，要一起调小 minGapFromBody。
                    Vector3 pp = transform.position;
                    float gapFirst = Vector3.Distance(
                        new Vector3(pp.x, 0f, pp.z),
                        new Vector3(execBodyAxis.x, 0f, execBodyAxis.z)) - execBodyCr;
                    Debug.Log("[Execution] 第一刀段最前点（" + retreatStartFrame.ToString("0")
                        + "f，开始后撤）：玩家距 BOSS 范围 " + gapFirst.ToString("0.00")
                        + "m（第一刀额外贴近 " + firstHitExtraClose.ToString("0.00")
                        + "m）→ 随后后退 X " + execThrust.ToString("0.00") + "m");
                }
            }
            if (!retreatEndLogged && st.normalizedTime >= retreatEndNt)
            {
                retreatEndLogged = true;
                if (debugLog)
                    Debug.Log("[Execution] 处决动画到 " + retreatEndFrame.ToString("0")
                        + "f：后撤结束（后退 X " + execThrust.ToString("0.00")
                        + "m），第二刀开始向前突刺");
            }
            // 实测动画自身的前向位移（Root Motion）：
            // ① 位置法（沿处决朝向投影，受软墙截断影响，仅作对照）；
            // ② 根位移增量法（Animator.deltaPosition 转到世界后累加，会正负抵消，只作对照）。
            // 自适应 X 用的是 LateUpdate 里"软墙截断前的位置法最大值"（fwdPeakUnclamped）。
            fwdAtRelease = Vector3.Dot(transform.position - execStandPoint, flatAxis);
            if (fwdAtRelease > fwdPeak) fwdPeak = fwdAtRelease;
            if (keepAnimRootMotion && animator != null)
            {
                // Animator.deltaPosition 已是世界空间（旧写法又乘了一次角色旋转 → 打出 -1.28m 的假数据）
                fwdTrue += Vector3.Dot(animator.deltaPosition, flatAxis);
            }
            if (st.normalizedTime >= releaseNt)
            {
                // 到交还帧：把特写推到 100% 回归（= 与 FreeLook 实时机位完全重合），再退出循环 →
                // 交还瞬间直接销毁特写机位就没有任何跳变（下一帧起 FreeLook 接管）。
                if (camReturnStarted && !camReturnDone)
                {
                    TickExitCamera(camReturnFromPos, camReturnFromRot, camReturnFromFov, 1f);
                    camReturnDone = true;
                }
                break;                                    // 恢复控制（不再等整段 4.1s 播完）
            }
            playTime += Time.deltaTime;
            safety += Time.deltaTime;
            if (safety > 30f) break;                      // 兜底：异常卡死也保证解锁
            // 控制锁重申：演出期间若有外部路径（受击 NotifyHurt 的 EnableControl+ 兜底等）
            // 解掉了 DisableControl+，这里立刻补回——"动画完全播完才恢复"是硬约束
            if (guard != null && !guard.IsControlLocked) guard.DisableControlPlus();
            // 位移锁重申：攻击链收尾等路径会 SetAttackLock(false)（实测处决期间玩家被自己的走位推着走），
            // 这里每帧补回。即便没补回，LateUpdate 的位置锁也会把外部位移整体抵消。
            if (movementProvider != null) movementProvider.SetAttackLock(true);
            camT += Time.deltaTime;
            // ===== 特写回拉（closeupReturnFrame → controlReleaseFrame，按动画进度，交还帧完全回归）=====
            // 用动画自己的归一化时间当进度（不是墙钟），所以卡肉/变速时也跟动画一致，且到 60f 必定 100%。
            if (st.normalizedTime >= camReturnNt)
            {
                if (!camReturnStarted)
                {
                    camReturnStarted = true;
                    if (camGo != null)
                    {
                        camReturnFromPos = camGo.transform.position;
                        camReturnFromRot = camGo.transform.rotation;
                    }
                    camReturnFromFov = vcam != null ? vcam.m_Lens.FieldOfView : camBlendFromFov;
                    if (debugLog)
                        Debug.Log("[Execution] 处决动画到 " + closeupReturnFrame.ToString("0")
                            + "f：特写开始回拉（到交还帧 " + controlReleaseFrame.ToString("0") + "f 完全回归）");
                }
                float camK = Mathf.InverseLerp(camReturnNt, Mathf.Max(releaseNt, camReturnNt + 0.0001f), st.normalizedTime);
                camK = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(camK));
                TickExitCamera(camReturnFromPos, camReturnFromRot, camReturnFromFov, camK);
                if (camK >= 0.999f) camReturnDone = true;
            }
            else
            {
                TickCloseupCamera(Mathf.Clamp01(camT / Mathf.Max(closeupBlendIn, 0.0001f)));
            }
            yield return null;
        }

        // 阶段 2 诊断：播到交还帧的实际用时——"处决像没发生"这类问题看这一行就能定性
        // （用时≈0 = 状态没进去；≈ releaseNt×clip 时长 = 正常）
        if (aborted)
            Debug.LogWarning("[Execution] 处决动画未播到交还帧即被接管中断（已播 " + playTime.ToString("0.00")
                + "s，实际状态 hash=" + lastHash + "，处决状态 hash=" + execStateHash + "）");
        else if (debugLog)
            Debug.Log("[Execution] 处决动画播到交还帧 " + controlReleaseFrame + "f（用时 " + playTime.ToString("0.00")
                + "s / 归一化 " + releaseNt.ToString("0.000") + "）→ 交还控制"
                + "｜动画前推实测（软墙截断前，取最大值）：" + fwdPeakUnclamped.ToString("0.00") + "m（自适应用）"
                + " / 位置法峰值 " + fwdPeak.ToString("0.00") + "m，根位移法累加 " + fwdTrue.ToString("0.00") + "m"
                + "，交还时距 BOSS 范围 " + Mathf.Max(0f, Vector3.Distance(
                    new Vector3(transform.position.x, 0f, transform.position.z),
                    new Vector3(clampAxis.x, 0f, clampAxis.z)) - execBodyCr).ToString("0.00") + "m"
                + "，本次采用 X_total=" + execAnimTravel.ToString("0.00") + "m / X(第二刀)="
                + execThrust.ToString("0.00") + "m，软墙（距轴心）"
                + wallFromAxis.ToString("0.00") + "m"
                + "，横向偏离峰值 " + execLatMax.ToString("0.00") + "m"
                + (execLatMax > 0.1f ? "（有外部推力介入）" : "（轨迹锁内，无侧向漂移）")
                + "，外部额外前推 " + execExternalForward.ToString("0.00") + "m"
                + (Mathf.Abs(execExternalForward) > 0.3f ? "（处决期间有脚本/物理在移动玩家，已被位置锁抵消）" : "")
                + (lineClampHit ? "，轨迹锁截断过= X 偏小" : ""));

        // 自适应：把本次"截断前"的实测最大前推量留给下一次（下次站位自动退够，软墙不再介入）
        if (keepAnimRootMotion && fwdPeakUnclamped > 0.1f)
            lastMeasuredForward = Mathf.Min(fwdPeakUnclamped, animForwardReachMax);   // 坏值不许带进下一把
        // 自适应 X（第二刀突进距离）= 突刺最远点前推 − 后退起始帧(19f)前推：
        // 下一次起手站位自动只退 (X_total − X)，第一刀够得着、第二刀又精准落回处决锚点。
        if (keepAnimRootMotion && retreatMarked && fwdPeakUnclamped > fwdAtRetreatStart + 0.1f)
        {
            lastMeasuredThrust = Mathf.Min(fwdPeakUnclamped - fwdAtRetreatStart, thrustDistanceMax);
            if (debugLog)
                Debug.Log("[Execution] 第二刀突进距离自适应：实测 X = " + lastMeasuredThrust.ToString("0.00")
                    + "m（突刺最远点 " + fwdPeakUnclamped.ToString("0.00")
                    + " − 后退起始帧 " + fwdAtRetreatStart.ToString("0.00") + "）");
        }
        // 轨迹锁截断：说明 X 配小了（动画比站位余量还长），本次被锁在软墙前
        if (lineClampHit)
            Debug.LogWarning("[Execution] 轨迹锁截断：动画前推超过站位余量 " + lineMaxForward.ToString("0.00")
                + "m（说明 X 偏小）。本次实测真实前推 " + fwdPeakUnclamped.ToString("0.00")
                + "m，下次已自动按实测值退位");
        // 软墙触发：只有"后退已经走完"的第二刀/锚点段还撞墙才是真的配置偏小；
        // 第一刀段贴到墙是 firstHitExtraClose 拉近的正常结果，打成普通日志。
        if (clampHitAtAnchor)
            Debug.LogWarning("[Execution] 软墙触发（第二刀锚点段）：玩家被挡在距 BOSS 轴心 "
                + wallFromAxis.ToString("0.00")
                + "m 处（说明落位间距/X 偏小）。本次实测真实前推 " + fwdPeakUnclamped.ToString("0.00")
                + "m，下次已自动按实测值退位");
        else if (clampHit && debugLog)
            Debug.Log("[Execution] 第一刀段贴到软墙（距轴心 " + wallFromAxis.ToString("0.00")
                + "m）：这是 firstHitExtraClose 拉近的正常结果；还想更近就调小 minGapFromBody");

        // ===== 阶段 3：收尾（到点即交还，不再等整段播完）=====
        // 3.0 处决伤害兜底：正常路径已在 executeDamageFrame 帧结算过；只有"演出开始后没走到结算帧
        //     就被异常路径跳出循环"才补一次。被受击/死亡接管（aborted）不补——处决没演完就不该掉血。
        if (!aborted && !execDamageApplied)
        {
            execDamageApplied = true;
            ApplyExecutionDamage();
        }
        // 3.1 解除 BOSS 压制：已在 bossReleaseFrame(默认 47f) 提前做过（解冻 + 受击 + 失衡条恢复），
        //     这里只兜底——演出被中断、没走到那一帧时补做，绝不让 BOSS 一直冻着。
        if (!bossReleased)
        {
            Vector3 attackerPos = transform.position;
            if (execBossAI != null) execBossAI.ReleaseSuppressionWithHitFrom(attackerPos);
            else if (execPoise != null) execPoise.ResumeImbalanceCountdown();
            if (debugLog) Debug.LogWarning("[Execution] BOSS 压制未按时(47f)解除，已在交还帧兜底解除");
        }
        bossReleased = false;      // 复位，供下一次处决使用
        EndPassThrough(); // 恢复角色碰撞（原样还原，不移位任何一方）

        // 3.2 恢复控制 + 回 Locomotion（过渡 locomotionFade=0.2s；剩余处决动画由混合带走）
        clampActive = false;                                      // 交还控制即撤朝向锁/轨迹锁/软墙，不再干涉玩家移动
        measureActive = false;
        // 2026-10-22 用户口径：处决结束离 BOSS 太近会像卡住，交还控制时沿远离 BOSS 的方向额外退 1m。
        if (!aborted && executionEndExtraDistance > 0f)
        {
            Vector3 back = new Vector3(-execAxisFlat.x, 0f, -execAxisFlat.z);
            if (back.sqrMagnitude > 0.0001f)
            {
                back.Normalize();
                float d = executionEndExtraDistance;
                if (playerCCRef != null) playerCCRef.Move(back * d);
                else transform.position += back * d;
                if (debugLog) Debug.Log("[Execution] 处决结束额外后退 " + d.ToString("0.00") + "m（远离 BOSS）");
            }
        }
        animator.applyRootMotion = animRootMotionPrev;            // 还原 Root Motion 开关（原地模式改过）
        animator.speed = 1f;
        animator.CrossFade("Locomotion", locomotionFade);
        if (movementProvider != null)
        {
            movementProvider.SetAttackLock(false);
            movementProvider.ResetMoveSpeed();
        }
        if (guard != null) guard.EnableControlPlus();
        // 处决演出结束/中断：停掉还没走完的音效排程（已起播的 AudioSource 会自然播完尾巴）
        if (executionAudioRoutine != null) { StopCoroutine(executionAudioRoutine); executionAudioRoutine = null; }
        isExecuting = false;
        BattleLog.Mark("EXECUTE_END", "");   // 探针：处决收尾（控制交还）
        execPoise = null;
        execAnchor = null;
        execBossAI = null;
        execAnchorPoint = null;
        if (debugLog) Debug.Log("[Execution] 处决结束，控制已交还（本次处决契约伤害 " + execDamageDealt + "）");

        // 3.4 特写交还：正常路径已在 closeupReturnFrame → controlReleaseFrame 之间按动画进度拉回正常机位
        //     （交还帧 = 与 FreeLook 实时机位完全重合 → 直接销毁即 0 跳变）；
        //     只有被中断、没走完回拉的情况才补一段兜底过渡。
        if (camGo != null && !camReturnDone)
        {
            Vector3 camPosFrom = camGo.transform.position;
            Quaternion camRotFrom = camGo.transform.rotation;
            float camFovFrom = vcam != null ? vcam.m_Lens.FieldOfView : camBlendFromFov;
            t = 0f;
            while (t < closeupBlendOut)
            {
                t += Time.deltaTime;
                TickExitCamera(camPosFrom, camRotFrom, camFovFrom,
                    Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / Mathf.Max(closeupBlendOut, 0.0001f))));
                yield return null;
            }
        }
        camReturnStarted = false;
        camReturnDone = false;
        RestoreCloseupCamera();
    }

    /// <summary>
    /// 兜底收口：组件被禁用/销毁而协程被强制中断时，同步解除控制与 BOSS 压制，
    /// 杜绝"锁泄漏 = 玩家永久不能动 / BOSS 永久压制"。
    /// </summary>
    private void OnDisable()
    {
        if (!isExecuting) return;
        isExecuting = false;
        StopAllCoroutines();
        if (execBossAI != null) execBossAI.ReleaseSuppression();
        else if (execPoise != null) execPoise.ResumeImbalanceCountdown();
        EndPassThrough();
        RestoreCloseupCamera();
        clampActive = false;
        if (animator != null)
        {
            animator.speed = 1f;
            animator.applyRootMotion = animRootMotionPrev;
        }
        if (movementProvider != null) movementProvider.SetAttackLock(false);
        if (guard != null) guard.EnableControlPlus();
        execPoise = null;
        execAnchor = null;
        execBossAI = null;
        execAnchorPoint = null;
        bossReleased = false;
        camReturnStarted = false;
        camReturnDone = false;
        Debug.LogWarning("[Execution] 演出中被强制中断：已同步解除控制与 BOSS 压制");
    }

    // ===== 特写相机 =====

    /// <summary>
    /// 特写 vcam：高优先级裸机（Body/Aim 清空，机位/朝向由本组件逐帧直写）。
    /// 起点=当前主相机机位（接管瞬间 0 跳变）；同时锁视角输入与锁定取景修正器（照大招口径）。
    /// </summary>
    private void CreateCloseupCamera()
    {
        camGo = new GameObject("ExecutionCamera");
        vcam = camGo.AddComponent<Cinemachine.CinemachineVirtualCamera>();
        vcam.Priority = 30; // FreeLook 为 10、大招为 25
        foreach (Cinemachine.CinemachineComponentBase comp in vcam.GetComponents<Cinemachine.CinemachineComponentBase>())
            Destroy(comp); // 清空 Body/Aim：transform 由协程直接控制

        var mainCam = Camera.main;
        camBlendFromFov = mainCam != null ? mainCam.fieldOfView : 45f;
        if (mainCam != null)
            camGo.transform.SetPositionAndRotation(mainCam.transform.position, mainCam.transform.rotation);
        camBlendFromPos = camGo.transform.position;
        SetFov(camBlendFromFov);
        closeupSideSign = closeupFlipSide ? -1f : 1f;
        sideVerified = !closeupAutoVerifySide;
        lookSmoothed = CloseupFocus();

        // 相机接管/交还一律硬切：Brain 默认混合是 2s EaseInOut，若走混合，特写前 2 秒画面是
        // "FreeLook 机位 × 特写机位"的混血（实测表现=玩家跑到了画面右侧），机位不落在设计值上。
        // 接管瞬间本 vcam 已与当前相机机位重合，硬切 0 跳变；交还前也贴到 FreeLook 实时机位，同样 0 跳变。
        brain = UnityEngine.Object.FindObjectOfType<Cinemachine.CinemachineBrain>();
        if (brain != null)
        {
            prevBlend = brain.m_DefaultBlend;
            brain.m_DefaultBlend = new Cinemachine.CinemachineBlendDefinition(
                Cinemachine.CinemachineBlendDefinition.Style.Cut, 0f);
            blendSaved = true;
        }

        freeLook = UnityEngine.Object.FindObjectOfType<Cinemachine.CinemachineFreeLook>();
        if (freeLook != null)
        {
            camReset = freeLook.GetComponent<PlayerCameraReset>();
            if (camReset != null)
            {
                camResetWasEnabled = camReset.enabled;
                camReset.enabled = false; // 锁定取景修正器会按 BOSS 投影扳机位，演出期间必须停
            }
            camInput = freeLook.GetComponent<Cinemachine.CinemachineInputProvider>();
            if (camInput != null) camInput.enabled = false; // 演出期间视角操控锁死
        }
        if (debugLog)
        {
            // 特写拉远自检：确认 Inspector 里的 closeupDistanceScale 确实生效（改完必须 Save 场景）
            Vector3 pf = transform.position + Vector3.up * closeupFocusHeight;
            float pct = 100f / Mathf.Max(closeupDistanceScale, 0.01f);
            Debug.Log("[Execution] 特写拉远：closeupDistanceScale = " + closeupDistanceScale.ToString("0.00")
                + " → 玩家屏幕尺寸 ≈ " + pct.ToString("0") + "%（100% = 原机位），机位距玩家胸口 "
                + Vector3.Distance(CloseupPosition(), pf).ToString("0.00") + "m");
        }
    }

    /// <summary>特写段逐帧：机位按"玩家侧后方"解析式给出，视线焦点向武器阻尼跟随。</summary>
    private void TickCloseupCamera(float blendK)
    {
        if (camGo == null) return;
        VerifyCloseupSide();
        Vector3 pos = Vector3.Lerp(camBlendFromPos, CloseupPosition(), Mathf.Clamp01(blendK));
        lookSmoothed = Vector3.Lerp(lookSmoothed, CloseupFocus(), Mathf.Clamp01(closeupLookSharp * Time.deltaTime));

        Transform tr = camGo.transform;
        tr.position = pos;
        Vector3 dir = lookSmoothed - pos;
        if (dir.sqrMagnitude > 0.0001f)
            tr.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
        SetFov(Mathf.Lerp(camBlendFromFov, closeupFov, Mathf.Clamp01(blendK)));
    }

    /// <summary>
    /// 机位：玩家位置 - 处决朝向×背后偏移 + 侧向偏移 + 高度（侧向 = 处决朝向的右手侧 × closeupSideSign）。
    /// 目标构图：玩家在画面左、BOSS 在画面右，机位在玩家侧后方（能看到一点玩家背后与武器）。
    /// 末尾再按 closeupDistanceScale 沿【看向焦点 → 机位】方向后退（看向点/构图方向不变）。
    /// </summary>
    private Vector3 CloseupPosition()
    {
        Vector3 side = Vector3.Cross(Vector3.up, execAxis) * closeupSideSign;
        Vector3 pos = transform.position
            - execAxis * closeupBackOffset
            + side * closeupSideOffset
            + Vector3.up * closeupHeight;
        return ApplyCloseupDistanceScale(pos);
    }

    /// <summary>
    /// 特写拉远：保持看向焦点（CloseupFocus）与“焦点 → 机位”方向完全不变，只把机位沿该方向往后挪，
    /// 使【机位 → 玩家胸口】的距离 = 原距离 × closeupDistanceScale（scale=2 → 玩家屏幕尺寸缩小一半）。
    /// 解 |focus + s·(pos−focus) − playerFocus| = scale·|pos − playerFocus| 的正根 s：
    ///   u = pos − focus, v = playerFocus − focus → uu·s² − 2(uv)·s + (vv − scale²·|u−v|²) = 0。
    /// 因为只沿视线方向后退，跟随的 lookSmoothed 方向不变，构图（玩家在左、BOSS 在右）原样保持。
    /// </summary>
    private Vector3 ApplyCloseupDistanceScale(Vector3 pos)
    {
        float scale = Mathf.Max(closeupDistanceScale, 0.01f);
        if (Mathf.Abs(scale - 1f) < 0.0001f) return pos;   // 1 = 原机位，零开销
        Vector3 focus = CloseupFocus();
        Vector3 playerFocus = transform.position + Vector3.up * closeupFocusHeight;
        Vector3 u = pos - focus;                            // 焦点 → 机位（拉远方向）
        float uu = Vector3.Dot(u, u);
        if (uu < 0.000001f) return pos;
        Vector3 v = playerFocus - focus;
        float uv = Vector3.Dot(u, v);
        Vector3 d0 = pos - playerFocus;                     // 机位 → 玩家胸口
        float target2 = scale * scale * Vector3.Dot(d0, d0);
        float disc = uv * uv - uu * (Vector3.Dot(v, v) - target2);
        float s = (uv + Mathf.Sqrt(Mathf.Max(disc, 0f))) / uu;
        if (s < 1f) s = 1f;                                 // 只许后退，不许比原机位更近
        return focus + u * s;
    }

    /// <summary>
    /// 画面左右一次性校验（首帧定死）：把本 vcam 先摆到"未混合的候选机位"、朝向焦点，
    /// 再用 **本机位自己的 transform.right**（引擎权威的相机局部 +X = 画面右）投影玩家与身体中心，
    /// BOSS 没落在玩家右侧就翻侧重摆。
    /// 不走 Camera.main：大脑何时接管本 vcam 不确定，早读一帧读到的是 FreeLook 的投影，
    /// 会把本来正确的构图误判成反的（实测=画面左右整个镜像，BOSS 在左、玩家在右）。
    /// </summary>
    private void VerifyCloseupSide()
    {
        if (sideVerified || !closeupAutoVerifySide || camGo == null) return;
        Transform tr = camGo.transform;

        Vector3 candPos = CloseupPosition();
        Vector3 candFocus = CloseupFocus();
        Vector3 dir = candFocus - candPos;
        if (dir.sqrMagnitude < 0.0001f) return;
        Vector3 fwd = dir.normalized;

        // 先把朝向摆到候选焦点上：transform.right 才是这台机位真正会用的画面横向基准
        tr.position = candPos;
        tr.rotation = Quaternion.LookRotation(fwd, Vector3.up);
        Vector3 right = tr.right;

        Vector3 pp = transform.position + Vector3.up * closeupFocusHeight - candPos;
        Vector3 bp = execBodyCenter + Vector3.up * closeupFocusHeight - candPos;
        if (Vector3.Dot(pp, fwd) <= 0.05f || Vector3.Dot(bp, fwd) <= 0.05f) return; // 目标在机位背后：本帧判不了
        sideVerified = true;

        if (Vector3.Dot(bp, right) >= Vector3.Dot(pp, right))
        {
            if (debugLog) Debug.Log("[Execution] 特写左右自检：构图正确（玩家在左、BOSS 在右）");
            return;
        }
        closeupSideSign = -closeupSideSign;
        if (debugLog) Debug.Log("[Execution] 特写左右自检：BOSS 未落在右侧 → 机位已翻到另一侧");
    }

    /// <summary>视线焦点：玩家中心 → 按武器位置加权 → 再按 lookBias 向玩家侧偏（BOSS 留在画面右侧）。</summary>
    private Vector3 CloseupFocus()
    {
        Vector3 playerFocus = transform.position + Vector3.up * closeupFocusHeight;
        Vector3 weapon = WeaponPosition();
        if (weapon != Vector3.zero && closeupWeaponBias > 0f)
            playerFocus = Vector3.Lerp(playerFocus, weapon, closeupWeaponBias);
        if (closeupLookBias >= 1f) return playerFocus;
        // BOSS 侧焦点：有对位锚点就压到锚点上（锚点=刀该落下的点，取景中心跟着它走，高度也参与）；
        // 否则压在自动身体中心 + 焦点高度（不动根节点，根常在脚下）。
        Vector3 bossFocus;
        if (execAnchorPoint != null)
        {
            bossFocus = execAnchorPoint.position;
            bossFocus.y = Mathf.Max(bossFocus.y, transform.position.y + 0.8f); // 锚点若贴地，抬到胸口附近防仰拍
        }
        else
        {
            bossFocus = execBodyCenter + Vector3.up * closeupFocusHeight;
        }
        return Vector3.Lerp(bossFocus, playerFocus, closeupLookBias);
    }

    /// <summary>玩家武器位置（刀 Hitbox 挂点；未挂载返回 zero 表示无武器参考）。</summary>
    private Vector3 WeaponPosition()
    {
        if (katanaEvents == null || katanaEvents.hitboxController == null) return Vector3.zero;
        return katanaEvents.hitboxController.transform.position;
    }

    /// <summary>退出特写：向 FreeLook 实时轨道机位贴合（位置/朝向/FOV 三重），重合后交还即 0 跳变。</summary>
    private void TickExitCamera(Vector3 posFrom, Quaternion rotFrom, float fovFrom, float k)
    {
        if (camGo == null) return;
        Vector3 want = freeLook != null
            ? FreeLookCamPos(freeLook)
            : transform.position - transform.forward * 5f + Vector3.up * 3f;
        // 3C 重构后 FreeLook.LookAt 是运行时创建的 PlayerCameraAimTarget（瞄准点，含侧向偏移），
        // 不是玩家本体。特写交还要贴合 FreeLook 的真实视轴 → 直接读该瞄准点位置。
        Vector3 lookWant = transform.position + Vector3.up * 1.2f;
        if (freeLook != null && freeLook.LookAt != null)
        {
            var aim = freeLook.LookAt.GetComponent<PlayerCameraAimTarget>();
            lookWant = aim != null ? aim.AimPosition : freeLook.LookAt.position;
        }
        float returnFov = freeLook != null ? freeLook.m_Lens.FieldOfView : camBlendFromFov;

        Transform tr = camGo.transform;
        tr.position = Vector3.Lerp(posFrom, want, Mathf.Clamp01(k));
        Vector3 dir = lookWant - tr.position;
        if (dir.sqrMagnitude > 0.0001f)
            tr.rotation = Quaternion.Slerp(rotFrom, Quaternion.LookRotation(dir.normalized, Vector3.up), Mathf.Clamp01(k));
        SetFov(Mathf.Lerp(fovFrom, returnFov, Mathf.Clamp01(k)));
    }

    /// <summary>销毁特写相机并恢复视角操控/锁定取景（照大招交还口径）。</summary>
    private void RestoreCloseupCamera()
    {
        if (camGo != null) Destroy(camGo);
        camGo = null;
        vcam = null;
        if (camInput != null)
        {
            camInput.enabled = true;
            camInput = null;
        }
        if (camReset != null)
        {
            camReset.enabled = camResetWasEnabled;
            camReset = null;
        }
        freeLook = null;
        // 默认混合的还原必须等相机大脑真正完成"特写 vcam → FreeLook"的切换（下一帧 LateUpdate）：
        // 若在切换前就还原成 2s EaseInOut，交还会退化成 2 秒混合，玩家一移动镜头就拖尾。
        if (brain != null && blendSaved)
        {
            if (isActiveAndEnabled) StartCoroutine(RestoreBlendAfterSwitch());
            else RestoreBlendNow();
        }
    }

    private System.Collections.IEnumerator RestoreBlendAfterSwitch()
    {
        yield return null; // 大脑本帧 LateUpdate 以硬切完成切换
        yield return null; // 再留一帧余量
        RestoreBlendNow();
    }

    private void RestoreBlendNow()
    {
        if (brain == null || !blendSaved) return;
        brain.m_DefaultBlend = prevBlend;
        brain = null;
        blendSaved = false;
    }

    private void SetFov(float fov)
    {
        if (vcam == null) return;
        var lens = vcam.m_Lens; // LensSettings 是 struct：取出—改—写回
        lens.FieldOfView = fov;
        vcam.m_Lens = lens;
    }

    /// <summary>
    /// FreeLook 实时轨道机位（照 PlayerUltimateSkill.FreeLookCamPos）：
    /// 按 Follow 位置 + XAxis/YAxis 对三 rig 插值，复现 Cinemachine 自身的轨道计算。
    /// </summary>
    private static Vector3 FreeLookCamPos(Cinemachine.CinemachineFreeLook fl)
    {
        Transform target = fl.Follow != null ? fl.Follow.transform : fl.transform;
        float y = Mathf.Clamp01(fl.m_YAxis.Value);
        float radius, height;
        if (y > 0.5f) // Y 轴上半段：Middle→Top
        {
            float k = (y - 0.5f) * 2f;
            radius = Mathf.Lerp(fl.m_Orbits[1].m_Radius, fl.m_Orbits[2].m_Radius, k);
            height = Mathf.Lerp(fl.m_Orbits[1].m_Height, fl.m_Orbits[2].m_Height, k);
        }
        else          // 下半段：Bottom→Middle
        {
            float k = y * 2f;
            radius = Mathf.Lerp(fl.m_Orbits[0].m_Radius, fl.m_Orbits[1].m_Radius, k);
            height = Mathf.Lerp(fl.m_Orbits[0].m_Height, fl.m_Orbits[1].m_Height, k);
        }
        return target.position
            + Quaternion.AngleAxis(fl.m_XAxis.Value, Vector3.up) * Vector3.back * radius
            + Vector3.up * height;
    }
}
