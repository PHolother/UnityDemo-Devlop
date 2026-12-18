using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using Script.Base.BattleAttribute;

/// <summary>
/// BOSS 决策核心（配合 BossAI.controller 使用；Test.controller 不受影响）。
/// 决策仅在慢步窗口（连段间隙）进行，tick 驱动。P0/P1 大改后的口径：
/// 1. **全局权重池**（P1）：候选 = 全部招式 ∩ 冷却就绪 ∩ 有效权重&gt;0；
///    权重 = 基础权重 × 条件修正(BossWeightMod) × 阶段修正(BossPhaseWeight) × 反复读惩罚。
///    已删除旧的"固定序列槽位"骨架——不再存在"某招够不到就卡住整条序列"的结构性死锁。
/// 2. **主动控距 + 意图走位**（P0）：慢步窗口径向维持目标战斗距离（desiredCombatDistance，可被阶段覆盖）；
///    抽中的招若距离不满足，则记为 pendingSkill 走位到它的 [距离下限,距离上限] 再出招——
///    "为了放某招而站到能放它的位置"，钢铁旋风等贴脸招因此第一次真正可达。
/// 3. **阶段**（P1）：BossPhase 表按条件（半血等）给每个阶段配决策间隔/冷却倍率/目标距离/空档容忍；
///    阶段只改权重与节奏，不改"能不能用"，因此不会引入卡死。切换时按比例缩放剩余冷却。
/// 4. 惩罚系统：被玩家连击 3 刀 → 强制防御；空档兜底从权重池抽（限频），不再固定 defense。
/// 5. 攻击锁定：发起攻击前硬转向对准玩家（攻前对准保证基本命中；距离不适导致的落空是正常的）。
/// 接口全部复用现有脚本：comboSelect(新参数) / AttackIndex / doSpike / doDefense /
/// doWhirlwind+doWhirlChain(龙卷链专用触发器：入边+链尾，免疫决策窗口清参)。
/// </summary>
public class BossAIController : MonoBehaviour
{
    [Header("决策参数")]
    [Tooltip("决策 tick 间隔（秒）：无阶段表时的兜底值。BossPhase 表可给每个阶段单独配「决策间隔」")]
    [SerializeField] private float tickInterval = 0.2f;
    [Tooltip("远距离阈值（米）：超过此距离快步接近，进入此范围才考虑攻击（侦测范围较大，减少玩家后撤导致的反复接近）")]
    [SerializeField] private float farDistance = 8f;
    [Tooltip("【仅决策日志用】距离档标签分界（米），不参与任何决策。\n" +
             "招式可达性现在由 BossSkills 每招自己的「距离下限/距离上限」决定")]
    [SerializeField] private float midDistance = 4f;
    [Tooltip("【仅决策日志用】距离档标签分界（米），不参与任何决策")]
    [SerializeField] private float closeDistance = 2f;
    [Tooltip("面向容差（度）：决策窗口内与玩家水平夹角小于此值才允许发起攻击，否则继续转身。" +
             "配置位置：Config/BossConfig.xlsx → BossAI 表 faceAngleTolerance（表为真值，此处仅兜底）。" +
             "⚠ 攻击期转向锁开启后，这个值就是命中率的闸门：出手后朝向不再修正，" +
             "所以它必须 ≤ asin(判定阈值 / 交战距离)。近身 1.2~1.4m、判定阈值 0.465m → 约 19~22°；" +
             "原来 40° 在 1.2m 处=0.77m 横向偏差，等于保证一部分招必空。默认 20")]
    [SerializeField] private float faceAngleTolerance = 20f;
    [Tooltip("慢步窗口中的转身速度")]
    [SerializeField] private float turnToPlayerSpeed = 9f;
    [Header("P0 控距（BOSS 主动选择站位）")]
    [Tooltip("目标战斗距离（米）：慢步窗口主动维持的径向距离——玩家贴身则后撤、拉开则逼近。\n" +
             "这是 P0 的核心旋钮：它决定 BOSS 站在哪，从而决定哪些招式够得着。可被 BossPhase 表的「目标距离」按阶段覆盖")]
    [SerializeField] private float desiredCombatDistance = 3.0f;
    [Tooltip("径向控距速度（米/秒）：朝目标距离收敛的速度")]
    [SerializeField] private float keepDistanceSpeed = 1.7f;
    [Tooltip("控距死区（米）：与目标距离之差在此范围内不移动，避免来回抖动。\n" +
             "⚠ 别调大：它同时会吃掉“为进某招的距离档”所需的微小修正（实测 0.4m 死区把 0.3m 的修正整段吃掉）")]
    [SerializeField] private float keepDistanceTolerance = 0.25f;
    [Tooltip("越界直接出招容差（米）：抽中的招只差这么点距离就不再走位、直接发（突刺从 1.9m 刺出完全合理）。\n" +
             "这是“走位空转”的主要解药——没有它，0.3m 的差距会换来 2 秒站桩")]
    [SerializeField] private float pendingFireTolerance = 0.5f;
    [Tooltip("慢步绕圈（切向）速度（米/秒）：沿玩家切向左右横移的速度（原 approachSpeed）")]
    [SerializeField] private float strafeSpeed = 1.65f;
    [Tooltip("意图走位超时（秒）：为放某招而走位，超时仍未进档就放弃并重新决策。\n" +
             "⚠ 别调大：走位期间不评估权重池（意图垄断），太长会把其它招饿死")]
    [SerializeField] private float pendingTimeout = 1.2f;

    [Header("P0 位移动画（Slide/Dodge 滑步）")]
    [Tooltip("触发滑步的最小距离差（米）：走位意图的档位与当前距离差超过此值，才值得播一次滑步动画。\n" +
             "没超过就用慢步细调（see MoveToDistance），避免小碎步也播大位移动画")]
    [SerializeField] private float repositionMinGap = 0.8f;
    [Tooltip("单次滑步的绝对位移上限（米）。**这是防「打不到 BOSS」的关键旋钮**：\n" +
             "实测动画原生位移 = 左/右/前滑 2.61~2.67m、后撤步 3.31m（均在 0.67~0.9s 内）。\n" +
             "不封顶的话，从贴脸后撤一次就到 4.8m 外，玩家够不着、节奏断掉。")]
    [SerializeField] private float dodgeMaxDistance = 2.2f;
    [Tooltip("「脱离贴脸」换位阈值（米）：没有走位意图、且与玩家近于此距离时，用左右滑步换位（替代脚本切向绕圈）")]
    [SerializeField] private float dodgeCrowdedDistance = 1.8f;
    [Tooltip("滑步冷却（秒）：两次滑步之间的最短间隔——次数控制之一")]
    [SerializeField] private float repositionCooldown = 7f;
    [Tooltip("每个阶段最多允许的滑步次数（防止 BOSS 变成一直滑）")]
    [SerializeField] private int repositionMaxPerPhase = 3;

    [Header("P1 反复读 / 兜底")]
    [Tooltip("反复读窗口：最近 N 次出招里出现过的招式要罚权重")]
    [SerializeField] private int recencyWindow = 2;
    [Tooltip("反复读惩罚系数：窗口内每出现一次，权重乘此值")]
    [SerializeField] private float recencyPenalty = 0.35f;
    [Tooltip("越界降权系数：当前距离不在该招 [距离下限,距离上限] 内时，权重乘此值。\n" +
             "作用 = 让“现在就能出”的招优先，减少“为了某招去走位”的次数（走位期间会垄断决策、饿死其它招）")]
    [SerializeField] private float outOfBandWeightScale = 0.55f;
    [Tooltip("兜底最小间隔（秒）：空档兜底本身也限频，防止「兜底→防御→兜底」变成刷招")]
    [SerializeField] private float fallbackMinInterval = 6f;

    [Header("P1 防饥荒（久未使用的招权重随时间上升）")]
    [Tooltip("补偿爬升时间（秒）：某招多久没用就吃满权重补偿。防「某招整局一次都不出」")]
    [SerializeField] private float staleWeightRamp = 12f;
    [Tooltip("补偿上限系数：久未使用的招权重最多放大到 (1+此值) 倍。0 = 关闭该机制")]
    [SerializeField] private float staleWeightBonus = 2f;

    [Tooltip("强力瞄准角度阈值（度）：启用强力瞄准的动画，出招瞬间若与玩家夹角 ≤ 此值\n则瞬间硬转对准玩家（无偏置，精确锁定），保证直线突进命中。\n仅对启用强瞄的动画生效（目前只有 SpikeAttack11），其它动画不受影响")]
    [SerializeField] private float strongAimAngle = 45f;
    [Tooltip("强瞄过渡时长（秒）：强力瞄准时在此时长内平滑转向玩家（不突兀），\n期间抑制动画 RootQ 旋转，Slerp 独占转向")]
    [SerializeField] private float spikeAimDuration = 0.6f;

    [Header("攻击期转向锁（红线：抬手即承诺）")]
    [Tooltip("开启后：进入任何带伤害帧的攻击状态（combo1 四段 / 蓄力释放 / 突刺 / 回身斩 / 跳劈 / 旋风三态 / 上挑下劈 / 反击），" +
             "脚本侧一律不再改朝向——AimAtPlayer、强瞄、出招硬转、慢步转向全部拦下。" +
             "动画自带的 root 旋转是固定编排、玩家可预读，不受影响。" +
             "目的：玩家看到抬手就能确定挨打方向、躲得掉；并避免伤害帧内还在转向造成擦身而过")]
    [SerializeField] private bool attackYawLock = true;

    [Tooltip("攻击位移的最小保持距离（米）：攻击中 BOSS 自身的 root 位移不许把「与玩家的距离」压到这个值以下" +
             "（只剥掉朝玩家那一分量，切向位移保留）。0=关闭。" +
             "依据 2026-10-15 实测（ProbeLogs/blade_volume_log.txt）：蓄力下砸链每段前冲 0.7~0.9m，" +
             "把 BOSS 从 1.5m 一路顶到 0.69m；而下劈刀弧在 0.9m 以内是从玩家头顶掠过" +
             "（实测最近间隙 +0.136m @刀身Y=2.01，玩家 Hurtbox 顶端 1.83）——必然空挥")]
    [SerializeField] private float attackLungeStopDistance = 1.3f;

    [Header("攻击期强力瞄准（蓄力攻击的后续招）")]
    [Tooltip("进入这些攻击状态后，先用「强力瞄准」把朝向精确对准玩家（角速度受限、期间抑制动画 root 旋转），" +
             "到该招第一个伤害帧（OnDamageStart 动画事件）立刻收口锁死——抬手到落刀之间仍可被玩家躲，" +
             "但挥出去的方向保证对着玩家当前位置。名称 = Animator 状态名（shortName）。空数组 = 关闭。\n" +
             "2026-10-18 用户点名要开的：Combo1_Attack01/02/03/08、Jump_SpAttack2、Jump_Sweep、" +
             "CounterAttack、Pick&Slashx2、Whirl_Start（后两个见下面两个专用名单）。\n" +
             "⛔ 2026-10-21 已把 TurnBackExecution2（回身斩）移出本名单：该 clip 的挥砍方向就是「BOSS 身后」" +
             "（实测刀刃从身前抬到身后 1~3m 低扫并命中玩家，见 ProbeLogs/blade_volume_log.txt），" +
             "脚本把身体转向玩家会让整段挥砍跟着转 180° ⇒ 反而劈向突刺方向（用户实测「转 360° 后朝突刺方向斩」）。")]
    [SerializeField] private string[] strongAimAttackStates =
    {
        "FocusR_Attack02", "FocusR_Attack08",
        "Combo1_Attack01", "Combo1_Attack02", "Combo1_Attack03", "Combo1_Attack08",
        "Jump_SpAttack2", "Jump_Sweep",
        "CounterAttack",
        "Pick&Slashx2",
    };
    [Tooltip("「多段伤害窗口之间再瞄」名单：这些状态在每次 OnDamageEnd 后会重新开始强力瞄准，直到下一个 OnDamageStart。" +
             "用于两段伤害窗的招式（Pick&Slashx2 的两段上挑）——否则只有第一段会瞄准。")]
    [SerializeField] private string[] strongAimMultiWindowStates = { "Pick&Slashx2" };
    [Tooltip("「仅进场瞬瞄」名单：伤害帧几乎在进入状态同一瞬间开启、没有前摇可瞄的状态" +
             "（Whirl_Start 的 OnDamageStart 在 clip 0.008s，speed 0.8 ⇒ 进场约 0.01s 就开窗）。" +
             "这些状态只在进入瞬间做一次 yaw 对齐（不抑制动画旋转、不持续跟踪），避免把旋风自己转起来的那圈拧掉。")]
    [SerializeField] private string[] strongAimSnapOnlyStates = { "Whirl_Start" };
    [Tooltip("攻击期强力瞄准的转向角速度上限（度/秒）：300 ≈ 0.3s 转 90°；<=0 = 瞬间对准（不推荐，会突兀）")]
    [SerializeField] private float strongAimTurnSpeed = 450f;
    [Tooltip("攻击期强力瞄准的最长持续时间（秒）：伤害帧动画事件丢失/被过渡吞掉时的兜底收口，到点必锁")]
    [SerializeField] private float strongAimAttackMaxDuration = 1.5f;
    [Tooltip("攻击期强力瞄准的收口对齐上限（度）：伤害帧那一帧若残余夹角 ≤ 此值就一次对准（一帧最多转这么多，不会突兀）；" +
             "残余更大说明追踪没跟上，不硬掰（留朝向误差）")]
    [SerializeField] private float strongAimSnapAngle = 20f;

    [Header("回身斩原地化（2026-10-21 用户口径：突刺结束后满足条件 ⇒ 原地回身斩）")]
    [Tooltip("开启后：TurnBackExecution2（回身斩）整段不应用动画 root 位移——BOSS 留在突刺落点原地挥砍。\n" +
             "依据：该 clip 自带前冲再回撤（RootT.z 2.9 → 3.0 → 1.2 → 1.85，净 +1.85m），会把 BOSS 从身后的玩家那里推走。\n" +
             "⛔ 只清零位移，绝不给回身斩加脚本瞄准：本 clip 的挥砍方向是「身后」（实测刀刃扫到身后 1~3m 并命中玩家），" +
             "一旦脚本把身体转向玩家，整段挥砍就跟着转 180° ⇒ 变成朝突刺方向劈。朝向保持动画原生。\n" +
             "关掉即回滚到旧行为（保留 root 位移）。配置位置：GreatSword Boss → BossAIController「回身斩原地化」段")]
    [SerializeField] private bool turnBackInPlace = true;

    [Header("调试")]
    [Tooltip("在 Console 输出每次决策")]
    [SerializeField] private bool debugDecision;
    [Tooltip("在 Console 输出转身追踪过程")]
    [SerializeField] private bool debugFacing;
    [Tooltip("DEBUG：只发 R 手蓄力下砸（FocusEnergyFromIdleR / FocusR_Attack02），用于命中率排查")]
    [SerializeField] private bool debugFocusR;
    [Tooltip("DEBUG：开启调试招式前，BOSS 开局先释放一次突刺")]
    [SerializeField] private bool debugSpikeFirst = true;
    // 调试状态机：0=待开局突刺 1=开局突刺已放/进入调试循环 2=下一招放R 3=下一招放L
    private int debugState;
    [Tooltip("DEBUG：只发 Pick&Slashx2 + 钢铁旋风（龙卷链），用于旋风冻结排查")]
    [SerializeField] private bool debugSteelWind;
    [Tooltip("DEBUG：勾选后 BOSS 开局被拉到玩家面前 6m（测试站位）")]
    [SerializeField] private bool debugScene;
    [Tooltip("DEBUG：招式展示模式——BOSS 依次循环展示所有招式（固定机位录制用）。位移招式播完快步跑回原点再转身")]
    [SerializeField] private bool debugShowcase;
    [Tooltip("DEBUG：showcase 招式顺序（依次循环）")]
    [SerializeField] private string[] showcaseSkillOrder = { "combo1", "spike", "jump", "whirl", "focus", "defense" };

    [Header("空中攻击 AirAttack（血量线下只放一次）")]
    [Tooltip("触发血量比例（0~1）：BOSS 当前血量低于 maxHealth×此值时，在下一个决策窗口释放空中攻击。" +
             "配置位置：本组件 Inspector；本值不受 BossConfig.xlsx 覆盖")]
    [SerializeField] private float airAttackHpThreshold = 0.5f;
    [Tooltip("调试：无视血量强制释放一次空中攻击（仍受「只放一次」限制）。验证完记得关")]
    [SerializeField] private bool debugAirAttack;
    private bool airAttackUsed;        // 本场已释放（成功启动后置 true；不随热重载/失衡/受击复位）
    private bool airAttackPending;     // 血量已过线，等待决策窗口
    private bool airAttackBeginWarned; // Begin 失败只告警一次（避免每 tick 刷屏）
    private BossAirAttackController airAttackCtrl;

    [Header("失衡无法行动")]
    [Tooltip("失衡持续秒数（BossConfig.xlsx BossBase 的 imbalanceDuration 配置）：触发瞬间开始倒计时，与伤害无关")]
    [SerializeField] private float imbalanceDuration = 10f;
    private Script.Base.BattleAttribute.Poise bossPoise;
    private float imbalanceTimer;
    private Coroutine imbalanceSequenceRoutine; // 失衡序列轮换协程句柄（Update 失衡分支自愈重启用）
    private int imbalanceRotationIndex;         // 失衡序列轮替索引（独立于正常权重池的抽取）
    private bool imbalanceInterrupted;          // 失衡期被命中：四向受击 = 打断当前轮替项的信号

    // 失衡入场受击锁（用户口径 2026-10-18）：失衡触发瞬间立刻播的四向受击动画不可被打断/重播；
    // 该动画播完解锁，之后的失衡期受击照常"每次命中重播"（可被打断）。
    private bool imbalanceEntryHurtLock;
    private Coroutine imbalanceEntryHurtRoutine;
    [Tooltip("失衡入场受击的最长锁定时间（秒，真实时间）：动画被压制定格/动画事件丢失时的兜底解锁")]
    [SerializeField] private float imbalanceEntryHurtMaxLock = 6f;
    private bool deathTerminalHandled;          // 死亡终局已执行（幂等闸门：看门狗/Update守卫/释放闸门共用）
    private bool deathPresentationStarted;      // 死亡表现（播倒地）已启动（幂等：压制期延迟到释放后播一次）
    private bool battleStarted;                 // 已进战（首次进入战斗慢步）：背剑 Idle 兜底开关
    private float preBattleIdleTimer;           // 进战后停留在战斗前 Idle（背剑）的累计时长（兜底触发用）
    private const float PreBattleIdleGrace = 0.25f; // 进战后允许停留在战斗前 Idle 的宽限（秒），超过即兜底送回慢步

    [Header("打断受击（冲击力/强韧度系统）")]
    [Tooltip("受击动画持续时长（秒）：打断后等这么久再回战斗慢步（EquipAndTurnToPlayer 只在开局播）")]
    [SerializeField] private float hitReactDuration = 1.2f;
    private Script.Base.BattleAttribute.BossToughness bossToughness; // 与 Poise/Health 同挂 BattleAttributes 物体
    private Script.Base.BattleAttribute.BattleAttributes bossBattleAttributes; // 伤害结算源（BossSkills「伤害倍率」写入处）
    // 伤害倍率的「按状态生效」机制（2026-10-22 用户口径：蓄力下砸 ×2 只在蓄力下砸那一下，其后各段恢复普通伤害）：
    // activeSkillDamageMultiplier = 当前招式在 BossSkills 表里的倍率；activeMultiplierStateHashes 非空时，
    // 只有进入名单内的状态才吃倍率，其它状态一律归一为 ×1（名单为空 = 整条招式链生效，旧行为）。
    private float activeSkillDamageMultiplier = 1f;
    private HashSet<int> activeMultiplierStateHashes;
    private bool prevImbalanced;      // 失衡边沿检测：true→false 瞬间 = 失衡结束（强韧度归位 1）
    private Coroutine recoveryRoutine; // 受击恢复协程句柄（打断/失衡/压制共用，防双协程打架）

    [Header("冷却（秒）—— 配表为真值")]
    [Tooltip("combo1 基础冷却（秒）。配置位置：Config/BossConfig.xlsx → BossSkills 表 combo1 组的「冷却」；" +
             "启动/热重载时由 ApplySkillCooldownsFromTable 覆盖，Inspector 值仅在表里查不到该招式时兜底")]
    [SerializeField] private float combo1Cooldown = 5f;
    [Tooltip("spike 基础冷却（秒）。配置位置：BossConfig.xlsx → BossSkills 表 spike 组的「冷却」")]
    [SerializeField] private float spikeCooldown = 8f;
    [Tooltip("jump 基础冷却（秒）。配置位置：BossConfig.xlsx → BossSkills 表 jump 组的「冷却」")]
    [SerializeField] private float jumpAttackCooldown = 12f;
    [Tooltip("whirl 基础冷却（秒）。配置位置：BossConfig.xlsx → BossSkills 表 whirl 组的「冷却」")]
    [SerializeField] private float whirlwindCooldown = 12f;
    [Tooltip("focus 基础冷却（秒）。配置位置：BossConfig.xlsx → BossSkills 表 focus 组的「冷却」")]
    [SerializeField] private float focusEnergyCooldown = 15f;
    [Tooltip("defense 基础冷却（秒）。配置位置：BossConfig.xlsx → BossSkills 表 defense 组的「冷却」")]
    [SerializeField] private float defenseCooldown = 6f;

    [Header("惩罚系统")]
    [Tooltip("玩家连续命中几次后 BOSS 强制进入防御")]
    [SerializeField] private int punishedHits = 3;
    [Tooltip("惩罚计数的重置时间（秒）：超过此时间未被命中则清零")]
    [SerializeField] private float punishmentResetTime = 5f;

    [Header("随机轮换")]
    [Tooltip("combo1 允许连续出现的最大次数（之后强制换其它招式，直到别的招出现才重置）")]
    [SerializeField] private int combo1MaxStreak = 2;
    [Tooltip("combo1 连续计数（运行期）")]
    [SerializeField] private int combo1Streak;

    // ===== Showcase 展示模式运行期状态 =====
    private int showcaseIndex;      // 当前展示的招式索引
    private int showcasePhase;      // 0=未进战/等待 1=招式播放中 2=等播完 3=跑回原点
    private Vector3 showcaseOrigin; // 原点（进战前位置）
    private float showcaseOriginRotY; // 原点朝向（进战前）
    private bool showcaseInitialized;
    private float showcaseWaitTimer; // 招式播完回慢步后的小停顿
    private bool showcaseLastSkillMoves; // 上一个展示的招式是否位移（播完需回原点）
    private int showcaseSubStep;   // 招式内部子步骤（spike 两次突刺+回身斩、defense 演示）
    private string showcaseCurSkill; // 当前展示的招式名
    // Showcase 相机缓存
    private bool showcaseCamChecked;
    private GameObject showcaseCam;
    private GameObject playerCamGo;
    private Cinemachine.CinemachineFreeLook playerCamFreeLook;
    private GameObject proxyGo;

    private Animator animator;
    private Transform player;

    private int comboSelectHash;
    private int attackIndexHash;
    private int doSpikeHash;
    private int doDefenseHash;
    private int doWhirlwindHash;
    private int doWhirlChainHash;

    private static readonly int SlowWalkLeftHash = Animator.StringToHash("SlowWalk_Left");
    private static readonly int SlowWalkRightHash = Animator.StringToHash("SlowWalk_Right");
    private static readonly int IdleHash = Animator.StringToHash("Idle");
    private static readonly int HitHash = Animator.StringToHash("Hit");
    private static readonly int HitBHash = Animator.StringToHash("HitB");
    private static readonly int HitLHash = Animator.StringToHash("HitL");
    private static readonly int HitRHash = Animator.StringToHash("HitR");
    private static readonly int EquipAndTurnHash = Animator.StringToHash("EquipAndTurnToPlayer");
    private static readonly int DieStateHash = Animator.StringToHash("Die"); // 死亡状态（控制器已有状态+Die触发器，无出边）

    // 蓄力/待机蓄力后的出招状态：出招瞬间需要强制转向玩家
    private static readonly int FocusRAttack02Hash = Animator.StringToHash("FocusR_Attack02");
    private static readonly int FocusRAttack08Hash = Animator.StringToHash("FocusR_Attack08");

    // 龙卷链双上挑起手状态：进入瞬间布防链尾触发器 doWhirlChain
    private static readonly int PickAndSlashHash = Animator.StringToHash("Pick&Slashx2");
    private static readonly int WhirlStartHash = Animator.StringToHash("Whirl_Start");
    private static readonly int WhirlLoopHash = Animator.StringToHash("Whirl_Loop");
    private static readonly int WhirlEndHash = Animator.StringToHash("Whirl_End");

    // 普攻连段四态（combo1）
    private static readonly int Combo1Attack01Hash = Animator.StringToHash("Combo1_Attack01");
    private static readonly int Combo1Attack02Hash = Animator.StringToHash("Combo1_Attack02");
    private static readonly int Combo1Attack03Hash = Animator.StringToHash("Combo1_Attack03");
    private static readonly int Combo1Attack08Hash = Animator.StringToHash("Combo1_Attack08");

    // 突刺状态：位移放开钳制，保证突刺实际位移 > 突刺侦测距离（防止无限突刺）
    private static readonly int SpikeAttack11Hash = Animator.StringToHash("SpikeAttack11");
    private static readonly int TurnBackExecution2Hash = Animator.StringToHash("TurnBackExecution2");

    // 决策日志专用（jump/defense 的状态名 → 招式ID）
    private static readonly int JumpSpAttack2Hash = Animator.StringToHash("Jump_SpAttack2");
    private static readonly int JumpSweepHash = Animator.StringToHash("Jump_Sweep");
    private static readonly int SlideBHash = Animator.StringToHash("Slide_B");
    private static readonly int DefenseStartHash = Animator.StringToHash("Defense_Start");
    private static readonly int DefenseLoopHash = Animator.StringToHash("Defense_Loop");
    private static readonly int DefenseHitHash = Animator.StringToHash("Defense_Hit");
    private static readonly int CounterAttackHash = Animator.StringToHash("CounterAttack");
    private static readonly int DefenseBrokenHash = Animator.StringToHash("Defense_Broken");
    private static readonly int DefenseEndHash = Animator.StringToHash("Defense_End");

    // 位移动画（BossAI.controller 顶层状态；DodgeB 复用 Locomotion/Slide/Slide_B 的 clip）
    private static readonly int DodgeLHash = Animator.StringToHash("DodgeL");
    private static readonly int DodgeRHash = Animator.StringToHash("DodgeR");
    private static readonly int DodgeBHash = Animator.StringToHash("DodgeB");
    private static readonly int DodgeFHash = Animator.StringToHash("DodgeF");
    private static readonly int DoDodgeLHash = Animator.StringToHash("doDodgeL");
    private static readonly int DoDodgeRHash = Animator.StringToHash("doDodgeR");
    private static readonly int DoDodgeBHash = Animator.StringToHash("doDodgeB");
    private static readonly int DoDodgeFHash = Animator.StringToHash("doDodgeF");

    // 快步前进接近状态（SlowWalk ssm 内，comboSelect==2 触发）：起手 + 循环跑
    private static readonly int ApproachStartHash = Animator.StringToHash("ApproachStart");
    private static readonly int ApproachLoopHash = Animator.StringToHash("ApproachLoop");

    // 空中攻击（AirAttack）状态：脚本 Animator.Play 直驱，无 transition/参数；
    // Falldown 两态只用于空中失衡倒地→落地→起身（不算攻击动作，StateToSkillId 不映射它们）。
    private static readonly int AirJumpStartHash = Animator.StringToHash("AirJump_Start");
    private static readonly int AirJumpLoopHash = Animator.StringToHash("AirJump_Loop");
    private static readonly int AirJumpEndHash = Animator.StringToHash("AirJump_End");
    private static readonly int AirAttack01Hash = Animator.StringToHash("AirAttack01");
    private static readonly int AirAttack02Hash = Animator.StringToHash("AirAttack02");
    private static readonly int AirFalldownStartHash = Animator.StringToHash("AirFalldown_Start");
    private static readonly int AirFalldownEndHash = Animator.StringToHash("AirFalldown_End");

    // 状态切换检测（用于"进入某状态瞬间"的强制转向）
    private int prevStateHash;

    // ===== 攻击期转向锁（红线：抬手即承诺）=====
    // 带伤害帧的攻击状态：与 BossAI.controller 里 clips 含 OnDamageStart 的状态一一对应。
    // 进这些状态后脚本侧不许再改朝向（动画自带 root 旋转除外——那是固定编排、可预读）。
    private static readonly int[] DamageStateHashes =
    {
        Combo1Attack01Hash, Combo1Attack02Hash, Combo1Attack03Hash, Combo1Attack08Hash,
        FocusRAttack02Hash, FocusRAttack08Hash,
        SpikeAttack11Hash, TurnBackExecution2Hash,
        JumpSpAttack2Hash, JumpSweepHash,
        WhirlStartHash, WhirlLoopHash, WhirlEndHash, PickAndSlashHash,
        CounterAttackHash,
    };
    // 蓄力/前摇段（没有伤害帧）：允许继续跟踪玩家，进入"释放态"那一帧才锁死。
    private static readonly int[] PreCommitStateHashes =
    {
        Animator.StringToHash("FocusR_Start"),
        Animator.StringToHash("FocusR_Loop"),
    };
    private bool attackYawLocked;
    private int animSuppressToken;   // 旋转抑制的所有权令牌（见 Acquire/ReleaseAnimRotationSuppress）

    /// <summary>当前是否处于"攻击已发动、朝向已承诺"状态：其它组件据此放弃转向。</summary>
    public bool IsAttackYawLocked => attackYawLock && attackYawLocked;

    private int CurrentStateHash()
    {
        if (animator == null) return 0;
        return animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
    }

    private static bool InHashList(int[] list, int h)
    {
        if (list == null) return false;
        for (int i = 0; i < list.Length; i++) if (list[i] == h) return true;
        return false;
    }

    /// <summary>允许脚本转向的状态：决策窗口（慢步/接近/待机/进战）+ 蓄力前摇段。</summary>
    private bool IsTrackingAllowed()
    {
        int cur = CurrentStateHash();
        if (cur == 0) return false;
        if (cur == SlowWalkLeftHash || cur == SlowWalkRightHash) return true;
        if (cur == IdleHash || cur == EquipAndTurnHash) return true;
        if (cur == ApproachStartHash || cur == ApproachLoopHash) return true;
        if (InHashList(PreCommitStateHashes, cur)) return true;
        return false;
    }

    /// <summary>刷新转向锁：带伤害帧的攻击状态内锁死，其余允许跟踪。</summary>
    private void RefreshAttackYawLock()
    {
        bool locked = InHashList(DamageStateHashes, CurrentStateHash());
        if (locked == attackYawLocked) return;
        attackYawLocked = locked;
        if (debugFacing)
            Debug.Log("[BossAI] 转向锁 " + (locked ? "ON（攻击已发动，朝向承诺）" : "OFF（允许跟踪）")
                      + " state=" + CurrentStateName());
    }

    /// <summary>
    /// 取得"旋转抑制"的所有权（只有最后一个持有者能释放）：
    /// 修掉 AimAtPlayer 与 SpikeAimRoutine 两个协程互相踩 suppressAnimRotation 的问题。
    /// </summary>
    public int AcquireAnimRotationSuppress()
    {
        suppressAnimRotation = true;
        return ++animSuppressToken;
    }

    public void ReleaseAnimRotationSuppress(int token)
    {
        if (token == animSuppressToken) suppressAnimRotation = false;
    }

    // 连段冷却表
    private float cdCombo1;
    private float cdSpike;
    private float cdJump;
    private float cdWhirl;
    private float cdFocus;
    private float cdDefense;

    // 招式数据表（权重 / 条件 / 权重修正 / 阶段）
    private BossSkillTable skillTable;
    private bool firstAttackPending; // 开局必突刺待发（进战后接近到突刺范围触发一次）

    // 本场“必须各出一次”的兜底招式（用户 2026-10-23）：
    // 钢铁旋风 whirl / 跳劈 jump / 突刺 spike —— 即使权重池没抽到、或当前距离不在档位内，
    // 也强制安排一次；距离不够时先锁定意图走位（突刺太近会先后撤），到了再放。
    private readonly List<string> guaranteedOnceQueue = new List<string>();
    private readonly HashSet<string> guaranteedOnceUsed = new HashSet<string>();


    // ===== P1 全局权重池运行期 =====
    private readonly System.Collections.Generic.List<string> recentSkills =
        new System.Collections.Generic.List<string>();   // 最近出过的招（新→旧），用于反复读惩罚
    private string pendingSkill;      // 已选定但距离不满足、正在走位去够的招式
    private float pendingTimer;
    private float lastDashTime = -999f;   // 上次滑步时间（冷却计时）
    private float slideTravelled;         // 本次滑步已应用的位移（用于 dodgeMaxDistance 封顶）
    private int dashUsedInPhase;          // 本阶段已用滑步次数（阶段切换归零）
    // 防饥荒：每招上次被【AI 主动抽中】的时间。时间越久权重越高（见 EffectiveWeight）
    private readonly System.Collections.Generic.Dictionary<string, float> lastUsedTime =
        new System.Collections.Generic.Dictionary<string, float>();
    private bool attackCommanded;     // 本决策窗口已发过招：动画还没切进攻击状态前不许再发第二招
    private float lastFallbackTime = -999f;
    private Health cachedPlayerHealth;

    // ===== P1 阶段运行期（由 BossPhase 表驱动）=====
    private BossSkillTable.PhaseDef currentPhase;
    private float effTickInterval = 0.2f;
    private float effCooldownScale = 1f;
    private float effDesiredDistance = 3.4f;
    private float effFallbackDelay = 3f;

    // 慢步环绕：沿玩家切向随机左右移动（保持距离，不直线冲向玩家）
    private int circleDir = 1;      // 环绕方向（1=左 -1=右）
    private float circleSwitchTimer; // 换边计时

    // 空档兜底：连续无法出招超过 fallbackDelay 秒 → 强制触发兜底（不耗冷却）
    private float idleTimer; // 空档计时（有招可用时清零）

    // 惩罚计数
    private int playerHitStreak;
    private float lastHitTime;
    private Health bossHealth;

    [Header("数值实测日志（平衡调参用）")]
    [Tooltip("每 N 秒输出一行实测数据（时间 / BOSS血量 / 玩家血量 / 战意 / 处决机会 / 本段受击事件数）。" +
             "调参期默认开；数值定稿后关掉即可")]
    [SerializeField] private bool logBalanceTelemetry = true;
    [Tooltip("实测日志采样间隔（秒）")]
    [SerializeField] private float balanceTelemetryInterval = 5f;
    private float balanceTelemetryT;
    private float balanceTelemetryNext = 5f;
    private int balanceDamageEvents;

    [Header("决策日志（探针：写 <项目根>/Probe/BossAILog/）")]
    [Tooltip("每次决策 tick 写一行到 decision_*.csv：距离/档位/阶段/冷却/槽位/候选权重/最终出招/是否卡槽。\n" +
             "调参诊断用，不参与任何决策。也可以在 Config/BossConfig.xlsx → BossAI 表加一行 logDecisionCsv=0 关闭")]
    [SerializeField] private bool logDecisionCsv = true;
    [Tooltip("记录 Animator 状态切换到 state_*.csv：用来判断「选中的招到底播没播出来」和各状态停留时长")]
    [SerializeField] private bool logStateCsv = true;

    // ===== 决策日志运行期状态（纯观测，不参与逻辑）=====
    private string decisionLogPath;
    private string stateLogPath;
    private bool logsInitialized;
    private int decisionNo;            // 决策序号
    private int attackNo;              // 出招序号
    private float lastDecisionTime;
    private float lastAttackStartTime = -1f;
    private string lastChosenSkill = "";
    private int lastLoggedStateHash;
    private float lastStateChangeTime;
    private int logWriteFailures;
    // 本次决策快照（TryWeightedAttack / 各分支填充 → WriteDecisionLog 输出）
    private string logPool = "", logPending = "";
    private string logCandidates = "", logTotalWeight = "", logChosen = "";
    private bool logEmptySlot, logAttacked;

    // 转身追踪日志用
    private float lastLoggedAngle;

    // root motion 接管：本套动画全为 *Root 位移动画，若不接管会被动画曲线推着漂移+下坠，
    // 干扰 AI 面向与决策（表现为"进战不面向、攻击只向前、复读跳劈"）。
    // 方案：保留 root motion 位移（攻击手感），但旋转由脚本控制（决策窗口强制面向玩家），
    // 并钳制每帧位移幅度，防止大位移动画把 BOSS 推出战斗范围。
    [Header("Root Motion 接管")]
    [Tooltip("攻击连段每帧允许的最大位移（米），防止大位移攻击把 BOSS 推出战斗范围")]
    [SerializeField] private float attackMaxMovePerSec = 4f;
    [Tooltip("突刺连段每帧允许的最大位移（米）：突刺突进距离大，能跨越大侦测范围命中")]
    [SerializeField] private float spikeMaxMovePerSec = 9f;
    [Tooltip("快步接近（跑步）每帧允许的最大位移（米）")]
    [SerializeField] private float approachMaxMovePerSec = 5f;

    private float tickTimer;

    // 龙卷链采用双触发器（免疫决策窗口清参的时序竞态）：
    // doWhirlwind = 发招入边（慢步/ApproachLoop → Pick&Slashx2，即时出边同帧消费）；
    // doWhirlChain = 链尾边（Pick&Slashx2 播到 0.99 → SteelWhirlwind），在进入
    // Pick&Slashx2 的瞬间布防（见 CheckAttackStartTurn），消费前无其他过渡可误触。
    // 不再用 comboSelect=9 传链：整数参数跨过渡残留正是"旋风↔双上挑自持循环"的根源。

    /// <summary>
    /// 接管 root motion：攻击连段保留位移（受限幅）与动画旋转；
    /// 快步接近（Approach）应用跑步位移（受限幅）但旋转由脚本控制；
    /// 慢步/待机不应用 root motion 位移/旋转——实际移动与转向由脚本驱动。
    /// Unity 检测到 OnAnimatorMove 后不再自动应用根运动，改由这里手动处理。
    /// 垂直方向（y）不应用动画位移——上挑/跳攻类 clip 的 root y 曲线会累积把 BOSS 顶离地面；
    /// y 由 GravityScript 重力模块负责（CC.Move 驱动，保持贴地）。
    /// 位移统一走 CharacterController.Move：让 CC 的地面检测/碰撞生效（transform.position 直改会绕过）。
    /// </summary>
    private void OnAnimatorMove()
    {
        if (animator == null) return;

        // 大招压制期间：任何动画位移（含收尾 Hit）都不许推动 BOSS——必须钉在原地
        if (suppressed) return;

        // 空中攻击（含空中失衡倒地/起身）：腾空、垂直下落、落地与朝向全部由 BossAirAttackController 接管，
        // 这里必须早退——否则动画 root 的 Y 会被清零、攻击位移钳制会把 BOSS 拽走。
        if (airAttackCtrl != null && airAttackCtrl.IsAirborne) return;

        int cur = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;

        // 滑步（DodgeL/R/B/F）：位移完全由动画 root motion 提供，旋转由脚本控制（丢掉动画 RootQ）。
        // 放在决策窗口判断之前——Dodge 不是决策窗口状态，否则会落到下面攻击连段分支按招式限幅。
        if (cur == DodgeLHash || cur == DodgeRHash || cur == DodgeBHash || cur == DodgeFHash)
        {
            Vector3 dd = animator.deltaPosition;
            dd.y = 0f;                                   // 垂直分量交给重力模块
            // ★ 单次滑步总位移封顶：动画原生后撤 3.31m / 侧移 2.61m，不封顶会把玩家甩出攻击范围
            if (dodgeMaxDistance > 0f)
            {
                float remain = dodgeMaxDistance - slideTravelled;
                if (remain <= 0f) return;                // 已达上限：停止位移，动画继续播完
                if (dd.magnitude > remain) dd = dd.normalized * remain;
            }
            slideTravelled += dd.magnitude;
            MoveViaController(dd);
            return;
        }

        // 快步接近：应用跑步 root motion 位移（接近用），旋转由脚本转向控制
        // Showcase 跑回原点（phase 3）时：脚本已驱动位移，跳过 root motion 避免叠加
        if (cur == ApproachStartHash || cur == ApproachLoopHash)
        {
            if (debugShowcase && showcasePhase == 3)
            {
                return; // 位移由 MoveBackToOrigin 的 MoveViaController 驱动
            }
            Vector3 delta = animator.deltaPosition;
            delta.y = 0f; // 垂直分量交给重力模块
            float maxPerFrame = approachMaxMovePerSec * Time.deltaTime;
            if (delta.magnitude > maxPerFrame && maxPerFrame > 0f)
            {
                delta = delta.normalized * maxPerFrame;
            }
            MoveViaController(delta);
            return;
        }

        if (IsInDecisionWindow())
        {
            // 决策窗口（慢步/待机）：位移/旋转全由脚本控制，root motion 仅作视觉（不应用）
            return;
        }

        // 攻击连段：位移保留（钳制每帧幅度，防止大位移攻击把 BOSS 推出战斗范围）。
        // 位移上限从技能表读（BossSkills 各技能组，未配置用 SkillBase 默认）。
        Vector3 atkDelta = animator.deltaPosition;
        atkDelta.y = 0f; // 垂直分量交给重力模块

        // ★ 2026-10-21 回身斩原地化（用户口径：突刺结束后满足回身斩条件 ⇒ 原地回身斩）：
        // 该 clip 的 RootT.z 前冲再回撤（净 +1.85m），会把 BOSS 从身后的玩家那里推走 ⇒ 位移全删。
        // 朝向一律保持动画原生（不要把 BOSS 转向玩家，见 turnBackInPlace 的 Tooltip）。
        if (turnBackInPlace && cur == TurnBackExecution2Hash)
        {
            atkDelta = Vector3.zero;
        }

        float maxMove = GetMaxMoveForState(cur);
        float maxPerFrame2 = maxMove * Time.deltaTime;
        if (atkDelta.magnitude > maxPerFrame2 && maxPerFrame2 > 0f)
        {
            atkDelta = atkDelta.normalized * maxPerFrame2;
        }

        // 突刺位移方向 = 进入突刺时锁定的冲刺方向（覆盖动画位移方向，保留幅度）：
        // 冲刺方向在进入 SpikeAttack11 瞬间锁定一次（见 CheckAttackStartTurn），
        // 之后不再跟随玩家——穿过玩家后方向不反转，直线突进完整走完。
        // 若未锁定（异常进入），回退为动画自身方向。
        if (cur == SpikeAttack11Hash)
        {
            Vector3 dir = spikeLungeDir;
            if (dir.sqrMagnitude > 0.0001f)
            {
                // 收招段处理：动画冲刺峰值后自带回撤位移（deltaPosition 沿冲刺方向为负）。
                // 若应用会把 BOSS 往玩家方向拉回（重叠→碰撞恢复→被弹出）。
                if (Vector3.Dot(animator.deltaPosition, dir) < 0f)
                {
                    // 收招回撤帧：不应用回撤位移。
                    // 若此刻与玩家重叠（临界），主动沿冲刺方向继续平移离开玩家模型范围——
                    // 预期"收招一瞬间重叠就立刻继续向前穿出"。
                    if (PlayerRef != null)
                    {
                        Vector3 toPlayer = PlayerRef.position - transform.position;
                        toPlayer.y = 0f;
                        if (toPlayer.magnitude < 1.2f)
                        {
                            atkDelta = dir * (spikeMaxMovePerSec * 0.5f * Time.deltaTime);
                        }
                        else
                        {
                            atkDelta = Vector3.zero;
                        }
                    }
                    else
                    {
                        atkDelta = Vector3.zero;
                    }
                }
                else
                {
                    atkDelta = dir * atkDelta.magnitude;
                }
            }
        }
        // 攻击位移不许把 BOSS 顶进玩家怀里（实测依据见 attackLungeStopDistance 的 Tooltip）。
        // 只剥掉「朝玩家」那一分量，切向/其余分量保留；突刺走自己的穿体逻辑，不在此列。
        if (cur != SpikeAttack11Hash && attackLungeStopDistance > 0f && PlayerRef != null)
        {
            Vector3 toPlayer = PlayerRef.position - transform.position;
            toPlayer.y = 0f;
            float dToPlayer = toPlayer.magnitude;
            if (dToPlayer > 0.001f && dToPlayer < attackLungeStopDistance)
            {
                Vector3 inDir = toPlayer / dToPlayer;
                float closing = Vector3.Dot(atkDelta, inDir);
                if (closing > 0f) atkDelta -= inDir * closing;
            }
        }

        MoveViaController(atkDelta);

        // 攻击连段旋转：保留动画旋转（回身斩等招式依赖动画朝向）。
        // 强瞄期间跳过：动画自带 RootQ 旋转会与脚本 Slerp 叠加导致转头过快/突兀，
        // 抑制后强瞄转向时长严格生效（见 suppressAnimRotation）。
        if (!suppressAnimRotation)
        {
            transform.rotation *= animator.deltaRotation;
        }
    }

    /// <summary>
    /// 按当前 Animator 状态取该技能的位移上限（来自 BossSkills 技能表）。
    /// 技能未配置位移上限时用 SkillBase 默认值；无表时回退旧字段。
    /// </summary>
    private float GetMaxMoveForState(int cur)
    {
        if (skillTable != null)
        {
            string skillId = StateToSkillId(cur);
            if (skillId != null && skillTable.skills.TryGetValue(skillId, out var def))
            {
                return def.maxMove > 0f ? def.maxMove : skillTable.skillDefaultMaxMove;
            }
        }
        // 兜底：旧字段
        return (cur == SpikeAttack11Hash || cur == TurnBackExecution2Hash) ? spikeMaxMovePerSec : attackMaxMovePerSec;
    }

    /// <summary>
    /// Animator 状态 → 技能 ID 映射（供位移上限/回身斩查询）。
    /// </summary>
    private string StateToSkillId(int cur)
    {
        if (cur == SpikeAttack11Hash || cur == TurnBackExecution2Hash) return "spike";
        if (cur == Combo1Attack01Hash || cur == Combo1Attack02Hash || cur == Combo1Attack03Hash || cur == Combo1Attack08Hash) return "combo1";
        if (cur == WhirlStartHash || cur == WhirlLoopHash || cur == WhirlEndHash || cur == PickAndSlashHash) return "whirl";
        if (cur == FocusRAttack02Hash || cur == FocusRAttack08Hash) return "focus";
        // 空中攻击五态：仅供 IsInAttackAction/位移上限查询与状态日志；Falldown 两态不映射（失衡期不算攻击动作）
        if (cur == AirJumpStartHash || cur == AirJumpLoopHash || cur == AirJumpEndHash
            || cur == AirAttack01Hash || cur == AirAttack02Hash) return "airAttack";
        return null;
    }

    /// <summary>
    /// 是否处于攻击动作中（spike/combo1/whirl/focus 任一状态即算，含前摇/蓄力/收招；
    /// 状态未切走即算）。突刺反制加成判定用（CombatHandler 调用）。
    /// </summary>
    public bool IsInAttackAction
    {
        get
        {
            if (animator == null) return false;
            return StateToSkillId(animator.GetCurrentAnimatorStateInfo(0).shortNameHash) != null;
        }
    }

    /// <summary>
    /// 走 CharacterController 应用水平位移（触发地面检测/碰撞推挤）；
    /// 无 CC 时退回 transform 直改。
    /// </summary>
    private void MoveViaController(Vector3 delta)
    {
        var cc = GetComponent<CharacterController>();
        if (cc != null && cc.enabled) cc.Move(delta);
        else transform.position += delta;
    }

    // ===== 突刺穿体（临时调试，验证后保留/清理）=====
    // 阻挡链完整清单（玩家"像路障"被推着同步后退的根源）：
    // 1) BOSS CC vs 玩家 CC：capsule sweep 互撞（Default 层碰撞开）
    // 2) BOSS BlockerCapsule：fitToHurtbox=True → Play 时动态创建实体胶囊
    //    （非 trigger + kinematic Rigidbody，贴合 Hurtbox 半径 0.51）→ 与玩家 CC 物理推挤
    // 3) 玩家 BlockerCapsule：同样动态创建，贴合玩家 Hurtbox（半径 0.145）
    // 4) BOSS CharacterBlocker.BlockCharacters()：CC.Move 把 BOSS 推回保持 minDistance=2
    // 之前方案只禁 BOSS CC + Blocker 组件，漏了已创建的 BlockerCapsule 实体胶囊（禁用组件不删胶囊）
    private bool spikePassThrough;
    private Script.Base.Hitbox.CharacterBlocker bossBlocker;
    private Script.Base.Hitbox.CharacterBlocker playerBlocker;
    private System.Collections.Generic.List<Collider> ignoredPairs;
    // 突刺冲刺方向：进入 SpikeAttack11 瞬间锁定一次，穿过后不反转（根治抽搐）
    private Vector3 spikeLungeDir;
    // 强瞄期间抑制动画 root 旋转：AimAtPlayer 强瞄协程置 true，
    // OnAnimatorMove 跳过 deltaRotation 叠加——强瞄的 Slerp 是唯一转向源，
    // 保证转向时长严格生效（否则动画自带 RootQ 与脚本转向叠加，转头远超设定时长且突兀）。
    public bool suppressAnimRotation;
    // ⛔ 2026-10-21 教训：回身斩（TurnBackExecution2）**不要**做任何整段旋转接管、也不要进强瞄名单。
    // 该 clip 的挥砍方向就是 BOSS 身后（实测刀刃扫到身后 1~3m 并命中玩家）；脚本转 180° 会让整段
    // 挥砍改劈突刺方向（用户实测「转 360° 后朝突刺方向斩」）。回身斩只做「位移清零」。
    // 突刺起步强瞄协程引用：进入 SpikeAttack11 瞬间启动（平滑精确对准 + 同步冲刺方向）
    private Coroutine spikeAimCoroutine;

    // ===== 攻击期强力瞄准（蓄力后续招）运行期 =====
    // 与动画事件 AimAtPlayer 的区别：AimAtPlayer 在攻击状态内会被 attackYawLock 直接拦掉（=死代码），
    // 本机制正是补上"锁的前半段"——从进入攻击状态到第一个伤害帧之间持续精确对准，伤害帧一到就收口锁死。
    private int[] strongAimStateHashes = System.Array.Empty<int>();          // Inspector 名字列表 → hash（Awake 编译）
    private int[] strongAimMultiWindowHashes = System.Array.Empty<int>();   // 窗口间再瞄名单
    private int[] strongAimSnapOnlyHashes = System.Array.Empty<int>();      // 仅进场瞬瞄名单
    private int strongAimStateHash;        // 正在强瞄的状态 hash（0 = 未启用）
    private Coroutine strongAimRoutine;    // 强瞄协程句柄
    private int strongAimSuppressToken;    // 旋转抑制令牌（与 StartSpikeAim/AimAtPlayer 共用所有权令牌体系）
    /// <summary>是否正在攻击期强力瞄准（观测/调试用）。</summary>
    public bool IsAttackStrongAiming => strongAimRoutine != null;

    /// <summary>
    /// 突刺穿体：进入 SpikeAttack11 时彻底移除所有阻挡源，离开立即恢复。
    /// 1) 禁用 BOSS CC → MoveViaController 走 transform 直改（无视玩家 CC sweep）
    /// 2) 禁用双方 CharacterBlocker 组件（停 Update：BlockCharacters + FitBlockerToHurtbox）
    /// 3) 禁用双方已创建的 BlockerCapsule 实体胶囊（禁用组件不会删胶囊，必须显式关）
    /// 4) Physics.IgnoreCollision 切断玩家 CC 与 BOSS 全部实体 collider（双保险）
    /// </summary>
    private void SetSpikePassThrough(bool enabled)
    {
        if (spikePassThrough == enabled) return;
        spikePassThrough = enabled;
        var myCC = GetComponent<CharacterController>();

        if (bossBlocker == null) bossBlocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (playerBlocker == null && PlayerRef != null) playerBlocker = PlayerRef.GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        var playerCC = PlayerRef != null ? PlayerRef.GetComponent<CharacterController>() : null;

        if (enabled)
        {
            if (myCC != null) myCC.enabled = false;
            if (bossBlocker != null) bossBlocker.enabled = false;
            if (playerBlocker != null) playerBlocker.enabled = false;

            // 禁用双方 BlockerCapsule 实体胶囊（fitToHurtbox 动态创建的）
            if (bossBlocker != null) SetBlockerCapsuleActive(bossBlocker.gameObject, false);
            if (playerBlocker != null) SetBlockerCapsuleActive(playerBlocker.gameObject, false);

            // 双保险：切断玩家 CC 与 BOSS 全部实体 collider 的物理碰撞
            ignoredPairs = new System.Collections.Generic.List<Collider>();
            if (playerCC != null)
            {
                foreach (var col in GetComponentsInChildren<Collider>(true))
                {
                    if (col is CharacterController) continue; // BOSS CC 已禁用，无需 ignore
                    if (!col.enabled) continue;
                    Physics.IgnoreCollision(playerCC, col, true);
                    ignoredPairs.Add(col);
                }
            }
        }
        else
        {
            // 离开突刺：停止起步强瞄协程（若仍在跑），复位旋转抑制标记，
            // 避免异常状态切换后 suppressAnimRotation 残留导致后续招式 root 旋转全被抑制。
            if (spikeAimCoroutine != null)
            {
                StopCoroutine(spikeAimCoroutine);
                spikeAimCoroutine = null;
            }
            suppressAnimRotation = false;

            // 恢复碰撞前先处理"突刺结束与玩家重合"的临界情况：
            // 若 BOSS 与玩家过近（深度重叠），沿突刺方向继续穿过到玩家背后安全距离，
            // 再恢复碰撞——避免碰撞恢复瞬间把 BOSS 弹飞/顶到玩家身上。
            // 此时 CC 仍禁用，用 transform 直改（穿体语义延续）。
            SeparateFromPlayerOnRestore();

            if (myCC != null) myCC.enabled = true;
            if (bossBlocker != null) bossBlocker.enabled = true;
            if (playerBlocker != null) playerBlocker.enabled = true;

            if (bossBlocker != null) SetBlockerCapsuleActive(bossBlocker.gameObject, true);
            if (playerBlocker != null) SetBlockerCapsuleActive(playerBlocker.gameObject, true);

            if (ignoredPairs != null)
            {
                if (playerCC != null)
                    foreach (var col in ignoredPairs) Physics.IgnoreCollision(playerCC, col, false);
                ignoredPairs = null;
            }
        }
    }

    /// <summary>
    /// 玩家大招等演出复用突刺穿体机制：演出期间移除全部阻挡源（BOSS CC、双方 CharacterBlocker、
    /// 双方 BlockerCapsule 实体胶囊、玩家 CC×BOSS 碰撞体 IgnoreCollision），结束后恢复。
    /// 大招闪出轨迹距 BOSS 轴最近 0.49~0.70m，深穿 BOSS 胶囊——玩家 GravityScript 的空中
    /// CC.Move 去穿透会把玩家弹回 BOSS 表面（表现=反复尝试穿过但被阻挡），必须走此机制。
    /// </summary>
    public void SetPerformancePassThrough(bool enabled) => SetSpikePassThrough(enabled);

    /// <summary>
    /// 突刺结束恢复碰撞前：若与玩家深度重叠（临界情况），沿突刺方向直接穿到玩家背后安全距离，
    /// 避免碰撞恢复瞬间弹飞/顶到玩家身上。视觉上是"穿过去了"，到背后不明显。
    /// 方向用突刺锁定方向（spikeLungeDir）；若无，回退为远离玩家方向。
    /// </summary>
    private void SeparateFromPlayerOnRestore()
    {
        if (PlayerRef == null) return;
        float safeDist = 1.2f; // CC 半径和(0.6) + 余量，足够不重叠

        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0f;
        float dist = toPlayer.magnitude;
        if (dist >= safeDist) return; // 已安全，无需处理

        // 方向：优先突刺锁定方向（穿过玩家到背后）；若无效用远离玩家方向兜底
        Vector3 dir = spikeLungeDir;
        if (dir.sqrMagnitude < 0.0001f)
        {
            if (toPlayer.sqrMagnitude < 0.0001f) return; // 完全重合且无方向，无法处理
            dir = -toPlayer.normalized; // 远离玩家
        }

        // 穿到玩家背后：目标位置 = 玩家位置 沿突刺方向再推 safeDist
        Vector3 targetPos = PlayerRef.position + dir * safeDist;
        targetPos.y = transform.position.y;
        transform.position = targetPos;
    }

    /// <summary>
    /// 找到物体下的 BlockerCapsule 实体胶囊并设置 active。
    /// </summary>
    private void SetBlockerCapsuleActive(GameObject root, bool active)
    {
        foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
        {
            if (t.name == "BlockerCapsule")
            {
                t.gameObject.SetActive(active);
            }
        }

        // ★ 2026-10-23：重新启用 collider 会让「宿主 CC × 自己胶囊」的 IgnoreCollision 对失效。
        //   不立刻补回来的话，下一帧 CC.Move 的 overlap recovery 会沿胶囊轴把宿主顶上天
        //   （实机症状：突刺穿体收尾瞬间 BOSS 被顶飞）。补回后与 CharacterBlocker 每帧自检双保险。
        if (active && root != null)
            Script.Base.Hitbox.CharacterBlocker.RestoreSelfIgnore(root);
    }

    private void Awake()
    {
        animator = GetComponent<Animator>();
        // 压制（处决/大招）靠"停机"定格 BOSS：停机必须保留状态机当前状态，否则
        // animator.enabled=false → true 会回到控制器默认状态 Idle（战斗前背剑姿态），
        // 释放后一旦恢复编排的 Play 被过渡吞掉，BOSS 就永久停在背剑 Idle（BUG）。
        // 显式固定为 true，不依赖 Unity 版本的默认值。
        if (animator != null) animator.keepAnimatorStateOnDisable = true;
        bossHealth = GetComponentInChildren<Health>();
        comboSelectHash = Animator.StringToHash("comboSelect");
        attackIndexHash = Animator.StringToHash("AttackIndex");
        doSpikeHash = Animator.StringToHash("doSpike");
        doDefenseHash = Animator.StringToHash("doDefense");
        doWhirlwindHash = Animator.StringToHash("doWhirlwind");
        doWhirlChainHash = Animator.StringToHash("doWhirlChain");

        // 加载招式数据表（权重 / 条件 / 权重修正 / 阶段）
        skillTable = new BossSkillTable();
        skillTable.LoadAll();
        ApplySkillDamageMultiplier(null); // 启动即归一到 1（防场景里残留旧倍率）
        SeedLastUsedTime();               // 防饥荒计时起点 = 进战时刻（否则开局所有招都吃满补偿）
        ApplySkillCooldownsFromTable();   // BossSkills 的「冷却」列 = 真冷却（原先只解析不使用）
        firstAttackPending = skillTable.openingSpike;
        ResetGuaranteedOnce();
        SyncTurnBackFromSkillTable();
        BuildStrongAimStateHashes();   // 攻击期强力瞄准名单（Inspector 状态名 → hash）
        airAttackCtrl = GetComponent<BossAirAttackController>();   // 空中攻击控制器（同物体）
    }

    /// <summary>
    /// 防饥荒计时起点：进战时刻。（若初始化为 0，则 Time.time 一上来就远超 ramp，
    /// 所有招同时吃满补偿 = 等于没补偿；从进战开始计时才能让补偿随时间分化。）
    /// </summary>
    private void SeedLastUsedTime()
    {
        if (skillTable == null) return;
        foreach (var kv in skillTable.skills) lastUsedTime[kv.Key] = Time.time;
    }

    /// <summary>
    /// 本场兜底招式队列：钢铁旋风 → 跳劈 → 突刺，各强制至少一次。
    /// 只重置“是否已用”，不改权重；正常权重池仍可提前抽到它们。
    /// </summary>
    private void ResetGuaranteedOnce()
    {
        guaranteedOnceQueue.Clear();
        guaranteedOnceUsed.Clear();
        guaranteedOnceQueue.Add("whirl");
        guaranteedOnceQueue.Add("jump");
        guaranteedOnceQueue.Add("spike");
    }

    /// <summary>
    /// 把 BossSkills Sheet 各技能组的「冷却」写进上面 6 个冷却字段——让配表的冷却列真正生效。
    /// 口径：表里有的招式 → 以表值为准（覆盖 Inspector/场景值）；表里没有的招式 → 保留 Inspector 值。
    /// 注意：这里的值是「基础冷却」，实际出招时还会乘当前阶段的「冷却倍率」（BossPhase.cooldownScale）。
    /// 调用点：Awake（启动）与 ReloadSkillTable（Window/Refresh Config XLSX 热重载），改表即生效。
    /// </summary>
    private void ApplySkillCooldownsFromTable()
    {
        if (skillTable == null) return;
        int applied = 0;
        foreach (var kv in skillTable.skills)
        {
            float cd = kv.Value.cooldown;
            if (cd <= 0f) continue;   // 表里没填冷却：保留 Inspector 兜底值
            switch (kv.Key)
            {
                case "combo1": combo1Cooldown = cd; applied++; break;
                case "spike": spikeCooldown = cd; applied++; break;
                case "jump": jumpAttackCooldown = cd; applied++; break;
                case "whirl": whirlwindCooldown = cd; applied++; break;
                case "focus": focusEnergyCooldown = cd; applied++; break;
                case "defense": defenseCooldown = cd; applied++; break;
            }
        }
        Debug.Log("[BossAI] BossSkills「冷却」列已接线：" + applied + "/" + skillTable.skills.Count
            + " 个技能取表值（combo1=" + combo1Cooldown.ToString("0.##")
            + " spike=" + spikeCooldown.ToString("0.##")
            + " jump=" + jumpAttackCooldown.ToString("0.##")
            + " whirl=" + whirlwindCooldown.ToString("0.##")
            + " focus=" + focusEnergyCooldown.ToString("0.##")
            + " defense=" + defenseCooldown.ToString("0.##") + "）");
    }

    /// <summary>
    /// 把 spike 技能组的回身斩参数同步给 IfSlashBackAfterAttack（子攻击归属技能表）。
    /// </summary>
    private void SyncTurnBackFromSkillTable()
    {
        var slashBack = GetComponent<IfSlashBackAfterAttack>();
        if (slashBack != null) slashBack.ApplySpikeSkillTable(skillTable);
    }

    /// <summary>
    /// 重新加载招式数据表（编辑器菜单 Window/Refresh Config XLSX 调用）。
    /// 供策划改完 xlsx 的招式/序列/条件/冷却 Sheet 后热刷新。
    /// </summary>
    public void ReloadSkillTable()
    {
        if (skillTable == null) skillTable = new BossSkillTable();
        skillTable.LoadAll();
        ApplySkillCooldownsFromTable();   // 改表热重载：冷却列立即生效
        ApplySkillDamageMultiplier(lastChosenSkill); // 改表热重载：当前招式伤害倍率立即生效
        imbalanceRotationIndex = 0; // 失衡序列轮替索引同步重置
        pendingSkill = null;        // 丢弃旧的走位意图（招式表已换）
        pendingTimer = 0f;
        recentSkills.Clear();
        currentPhase = null;        // 强制重选阶段并按新阶段套用参数
        // 开局必突刺开关（配表 BossAI sheet）：进战后第一次出手必定突刺
        firstAttackPending = skillTable.openingSpike;
        ResetGuaranteedOnce();
        SyncTurnBackFromSkillTable();
        if (debugDecision)
        {
            Debug.Log($"[BossAI] 招式表已重载：{skillTable.skills.Count} 招式, {skillTable.weightMods.Count} 权重修正, {skillTable.phases.Count} 阶段, {skillTable.phaseWeights.Count} 阶段权重, 开局必刺={firstAttackPending}, 失衡序列=[{string.Join(",", skillTable.imbalanceSequence)}]");
        }
    }

    // ===== 失衡硬直 =====
    /// <summary>削韧满触发：BOSS 无法行动 imbalanceDuration 秒（Update 顶部分支处理）。</summary>
    private void OnImbalanceTriggered()
    {
        if (IsBossDead) return; // 死亡终局：尸体不再进入失衡（大招削韧事件可能落在尸体上）

        // 失衡音（Unbalanced.WAV）：削韧打满的同一拍，与失衡条破碎/硬直同步
        var imbalanceSfx = Script.Audio.AudioManager.Get();
        if (imbalanceSfx != null) imbalanceSfx.PlayUnbalanced();

        // ===== 空中失衡（第二轮追加，任务书 §18.4）：不立即落地 =====
        // 空中被打失衡 → 停发剑刃、播 Falldown 倒地 → 每帧垂直下落 → 落地起身；
        // 落地/下降由 BossAirAttackController 驱动，本组件只负责计时器/强韧度/碎片与序列守卫。
        if (airAttackCtrl != null && airAttackCtrl.IsAirborne)
        {
            CancelPendingIntent();
            imbalanceTimer = imbalanceDuration;
            Debug.Log("[BossAI] 失衡（空中）！播空中倒地流程（Falldown → 垂直下落 → 起身）");
            if (bossToughness != null) bossToughness.SetToImbalance();
            StopRecoveryRoutine();
            imbalanceRotationIndex = 0;
            imbalanceInterrupted = false;
            if (imbalanceSequenceRoutine != null)
            {
                StopCoroutine(imbalanceSequenceRoutine);
                imbalanceSequenceRoutine = null;
            }
            // ★2026-10-20 用户口径（修正）：空中失衡也要**正常失衡逻辑**——含全局 0.1x 慢放 + 玻璃碎片。
            // （旧口径是"空中失衡不播慢放"，已废弃）
            StartImbalanceImpact();
            airAttackCtrl.BeginAirImbalance();
            return;
        }

        CancelPendingIntent();   // 失衡接管：丢弃走位意图
        imbalanceTimer = imbalanceDuration;
        Debug.Log("[BossAI] 失衡！无法行动 " + imbalanceDuration.ToString("0.0") + " 秒（易伤窗口开启）");
        StartImbalanceImpact();
        // 失衡入场受击（用户口径 2026-10-18）：立刻切断当前动作（含正在播的滑步/钢铁旋风），
        // 播一次按玩家方位的四向受击并上锁——这一段受击动画不可被打断；播完解锁后照常可打断。
        PlayImbalanceEntryHurt();
        // 强韧度归位：失衡期 = imbalanceToughness（默认 0，无霸体；普攻 impact 1 > 0 可打断；
        // 蓄力 +2 后为 2 ⇒ 普攻打不断、突刺 3 可打断）
        if (bossToughness != null) bossToughness.SetToImbalance();
        // 停掉在跑的恢复协程：失衡序列接管动画编排，旧协程会顶着序列拨动画（双协程打架）
        StopRecoveryRoutine();
        // 失衡序列轮换：重置轮替从头开始，旧协程停掉（Update 失衡分支下一帧拉起新序列）
        imbalanceRotationIndex = 0;
        imbalanceInterrupted = false;
        if (imbalanceSequenceRoutine != null)
        {
            StopCoroutine(imbalanceSequenceRoutine);
            imbalanceSequenceRoutine = null;
        }
    }

    /// <summary>清掉四个滑步触发器的锁存（失衡接管、禁滑步时调用）。</summary>
    private void ResetSlideTriggers()
    {
        if (animator == null) return;
        animator.ResetTrigger(DoDodgeLHash);
        animator.ResetTrigger(DoDodgeRHash);
        animator.ResetTrigger(DoDodgeBHash);
        animator.ResetTrigger(DoDodgeFHash);
    }

    /// <summary>
    /// 失衡入场受击（用户口径 2026-10-18）：
    /// 失衡触发瞬间立刻切断当前动作（含正在播的滑步 / 钢铁旋风），按玩家方位播一次四向受击，
    /// 并在这段动画播完之前上锁——期间任何命中都不重播/打断它（=「失衡后的第一段受击动画不可被打断」）。
    /// 解锁后失衡序列才继续；之后的受击由 PlayImbalanceHitReaction 照常每次命中重播（可打断）。
    /// 顺带强制关闭攻击盒：本方法会打断正在播的攻击（伤害帧事件可能因此丢失）。
    /// </summary>
    private void PlayImbalanceEntryHurt()
    {
        if (animator == null) return;

        // 切断攻击：伤害帧是动画事件开的，被打断后 OnDamageEnd 可能永不执行 → 攻击盒会残留
        foreach (var hb in GetComponentsInChildren<Script.Base.Hitbox.HitboxController>(true))
            if (hb != null) hb.ForceDisableIfEnabled();

        // 切断正在播的招式：突刺强瞄 / 招式瞄准 / 动画旋转抑制一起复位（照 InterruptForHit 受击分支的写法），
        // 否则失衡入场受击期间旧招式的协程还在拧朝向、压着 root 旋转
        if (spikeAimCoroutine != null)
        {
            StopCoroutine(spikeAimCoroutine);
            spikeAimCoroutine = null;
        }
        StopAttackStrongAim();   // 攻击期强力瞄准：失衡入场受击立即收口
        suppressAnimRotation = false;
        var comboEvents = GetComponent<GreatSwordComboEvents>();
        if (comboEvents != null) comboEvents.StopAim();

        imbalanceEntryHurtLock = true;
        int hash = PlayerRef != null ? ResolveHitHash(PlayerRef.position) : HitHash;
        animator.Play(hash, 0, 0f);
        // 突刺穿体显式复位：CheckAttackStartTurn 要等状态机下一帧评估才读到新状态，
        // 若失衡正好在 SpikeAttack11 中触发，会把穿体（CC 关闭 + 玩家×BOSS IgnoreCollision）多留约 2s。
        // SetSpikePassThrough 幂等（内部 spikePassThrough == enabled 直接返回）。
        SetSpikePassThrough(false);
        // 状态切换副作用立刻走一遍：关攻击盒 + 复位突刺穿体（CC/IgnoreCollision）+ 刷新 prevStateHash
        CheckAttackStartTurn();
        // 最后一道清参（放在 Play + CheckAttackStartTurn 之后）：滑步触发器 + 发招触发器（doSpike/doDefense/
        // doWhirlwind/doWhirlChain）+ comboSelect/AttackIndex。触发器会锁存到被消费——不在这里清，
        // 失衡结束/序列送慢步时可能凭空补一记旋风或防御（含 Slide_B 滑步）。
        ResetSlideTriggers();
        ClearMoveParams();
        if (imbalanceEntryHurtRoutine != null) StopCoroutine(imbalanceEntryHurtRoutine);
        imbalanceEntryHurtRoutine = StartCoroutine(ImbalanceEntryHurtRoutine());
        Debug.Log("[BossAI] 失衡入场受击：" + HitHashName(hash)
            + "（这一段不可被打断；播完后失衡期受击恢复可打断）");
    }

    /// <summary>
    /// 失衡入场受击的"解锁"协程：等这段受击动画播完（离开四向受击态）后解除锁定。
    /// 时间口径：循环用帧推进、时限用真实时间——失衡触发时的全局慢放（0.1x 1s）会让动画时间极慢，
    /// 用 Time.deltaTime 计时会误判超时。死亡 / 失衡窗口结束 / 压制定格 都有兜底（见下）。
    /// </summary>
    private IEnumerator ImbalanceEntryHurtRoutine()
    {
        try
        {
            yield return null;   // Play 下一帧才生效

            // 等真正进入受击态（异常时最多等 0.5s 真实时间，避免死等）
            float t = 0f;
            while (!IsImbalanceHitState() && t < 0.5f && !IsBossDead && imbalanceTimer > 0f)
            {
                t += Time.unscaledDeltaTime;
                yield return null;
            }

            // 等受击动画播完（离开四向受击态）；上限 = imbalanceEntryHurtMaxLock（真实时间）
            t = 0f;
            while (IsImbalanceHitState() && !IsBossDead && imbalanceTimer > 0f
                   && t < imbalanceEntryHurtMaxLock)
            {
                t += Time.unscaledDeltaTime;
                yield return null;
            }

            // Hit→Idle 出边需要几帧：给 2 帧缓冲，避免解锁瞬间被新命中重播在出场帧上
            yield return null;
            yield return null;
        }
        finally
        {
            imbalanceEntryHurtLock = false;
            imbalanceEntryHurtRoutine = null;
        }
    }

    /// <summary>等失衡入场受击播完（锁定解除）：失衡序列在轮换开始前必须等它。</summary>
    private IEnumerator WaitImbalanceEntryHurtDone()
    {
        while (imbalanceEntryHurtLock && IsImbalanceSequenceAlive())
            yield return null;
    }

    /// <summary>收口失衡入场受击锁（失衡结束 / 死亡终局调用；幂等）。</summary>
    private void ExitImbalanceEntryHurt()
    {
        imbalanceEntryHurtLock = false;
        if (imbalanceEntryHurtRoutine != null)
        {
            StopCoroutine(imbalanceEntryHurtRoutine);
            imbalanceEntryHurtRoutine = null;
        }
    }

    /// <summary>
    /// 失衡期同步"角色推挤"开关（用户口径 2026-10-18：失衡后禁止滑步）：
    /// 失衡窗口内 BOSS 不做主动走位，若有角色贴身（玩家在攻击距离内），
    /// CharacterBlocker 每帧把 BOSS 从玩家身边推开＝观感就是「受击动画期间滑步」。
    /// 失衡期关掉推挤（CC 互挡仍然生效，玩家不会穿模），失衡结束恢复。
    /// </summary>
    private void SetBlockerPush(bool enabled)
    {
        if (bossBlocker == null) bossBlocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (bossBlocker != null && bossBlocker.pushEnabled != enabled)
            bossBlocker.pushEnabled = enabled;
    }

    /// <summary>
    /// 失衡轮换里禁止播放的招式（硬规则，表格配置也只是配置源）：
    /// defense 的入场动画是 Slide_B（后撤滑步）——失衡期禁止滑步（用户口径 2026-10-18），
    /// 即使表里配回 defense 也不播（其余招式照常由表格控制）。
    /// </summary>
    private static bool IsSkillForbiddenDuringImbalance(string skill)
    {
        return skill == "defense";
    }

    /// <summary>失衡序列里是否还有"可播项"（全部被禁/为空时，Update 不再每帧重复拉起序列协程）。</summary>
    private bool HasPlayableImbalanceSequence()
    {
        var seq = ActiveImbalanceSequence;
        if (seq == null || seq.Count == 0) return false;
        for (int i = 0; i < seq.Count; i++)
            if (!IsSkillForbiddenDuringImbalance(seq[i])) return true;
        return false;
    }

    // ===== 失衡冲击演出：全局慢放 + 玻璃碎片 =====
    private Coroutine imbalanceSlowMoRoutine;

    /// <summary>
    /// 失衡冲击演出（全局慢放 0.1x 1 秒）进行中——处决等演出必须等它"完全结束"再起手：
    /// 慢放期间起手会把处决的 0.2s 位移与 4.1s 动画一起拖进 0.1 倍速
    /// （实测表现=处决镜头拉过去了，但处决像没发生）。
    /// </summary>
    public bool IsImbalanceImpactActive => imbalanceImpactActive;
    private bool imbalanceImpactActive;

    private void StartImbalanceImpact()
    {
        Debug.Log("[BossAI] 失衡冲击演出：全局慢放 0.1x 1s + 玻璃碎片");
        imbalanceImpactActive = true;

        // ★ 2026-10-23 实机 BUG：顺序必须是「先起慢放，再做视觉」。
        //   打包后 Shader.Find("Custom/GlassShardRim") 拿不到着色器（没有材质引用、也不在 Always Included），
        //   SpawnImbalanceGlassShards 抛 ArgumentNullException 会把本方法中断在 StartCoroutine 之前 ⇒
        //   ① 没有全局缓速  ② imbalanceImpactActive 永远停在 true ⇒ 处决窗口永远不开。
        //   视觉失败绝不能再影响玩法（慢放/处决都在下面之前启动），所以 VFX 整段 try/catch。
        if (imbalanceSlowMoRoutine != null) StopCoroutine(imbalanceSlowMoRoutine);
        imbalanceSlowMoRoutine = StartCoroutine(ImbalanceSlowMoRoutine());

        try
        {
            SpawnImbalanceGlassShards(transform.position + Vector3.up * 1.5f);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[BossAI] 失衡玻璃碎片生成失败（已忽略，不影响慢放/处决）：" + e);
        }
    }

    /// <summary>
    /// 全局慢放 0.1x，真实时间 1 秒（unscaled 计时，不受慢放本身影响）。
    /// 期间每帧钉住 0.1x：防止防御控制器等系统的 timeScale 恢复把慢放提前踩断。
    /// </summary>
    private IEnumerator ImbalanceSlowMoRoutine()
    {
        float elapsed = 0f;
        Time.timeScale = 0.1f;
        while (elapsed < 1f)
        {
            elapsed += Time.unscaledDeltaTime;
            Time.timeScale = 0.1f;
            yield return null;
        }
        Time.timeScale = 1f;
        imbalanceImpactActive = false; // 缓速完全结束：此刻起玩家的攻击输入才能变处决
        Debug.Log("[BossAI] 全局慢放结束，timeScale 恢复 1.0");
    }

    /// <summary>
    /// 程序生成玻璃碎片特效（无预制资产）：BOSS 胸口爆发 24 片带棱角碎片，
    /// 自定义菲涅尔材质（边缘白、内部半透光）+ 自旋 + 重力下坠，播完自毁。
    /// 慢放期间粒子随 timeScale 一起慢动作（碎裂瞬间的电影感）。
    /// </summary>
    private void SpawnImbalanceGlassShards(Vector3 center)
    {
        var go = new GameObject("ImbalanceGlassShards");
        go.transform.position = center;
        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

        var main = ps.main;
        main.duration = 1.2f;
        main.loop = false;
        main.startLifetime = new ParticleSystem.MinMaxCurve(0.6f, 1.1f);
        main.startSpeed = new ParticleSystem.MinMaxCurve(3.125f, 6.875f);     // 用户要求降为当前50%（保留125%相对初版）：可见性与溅射距离折中
        main.startSize = new ParticleSystem.MinMaxCurve(0.35f, 0.525f);       // 再放大 175%（200~300%区间中点），随机跨度保持 50% 上限
        main.startColor = new Color(1f, 1f, 1f, 0.9f);                        // 纯白（用户定案：去蓝改白）
        main.gravityModifier = 1.3f;
        main.simulationSpace = ParticleSystemSimulationSpace.World;

        var emission = ps.emission;
        emission.rateOverTime = 0f;
        emission.SetBursts(new ParticleSystem.Burst[] { new ParticleSystem.Burst(0f, 24) });

        var shape = ps.shape;
        shape.shapeType = ParticleSystemShapeType.Hemisphere;   // 上半球喷洒：碎片向上撒布增加（重力再拉落成玻璃雨）
        shape.radius = 0.9f;
        shape.rotation = new Vector3(-90f, 0f, 0f);             // 半球开口从 +Z 转向 +Y（朝上）

        var rot = ps.rotationOverLifetime;
        rot.enabled = true;
        rot.z = new ParticleSystem.MinMaxCurve(-540f, 540f);

        var sizeOverLife = ps.sizeOverLifetime;
        sizeOverLife.enabled = true;
        sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0.15f));

        var col = ps.colorOverLifetime;
        col.enabled = true;
        var grad = new Gradient();
        grad.SetKeys(
            new GradientColorKey[]
            {
                new GradientColorKey(Color.white, 0f),
                new GradientColorKey(Color.white, 1f)
            },
            new GradientAlphaKey[]
            {
                new GradientAlphaKey(1f, 0f),
                new GradientAlphaKey(0.9f, 0.6f),
                new GradientAlphaKey(0f, 1f)
            });
        col.color = grad;

        var renderer = ps.GetComponent<ParticleSystemRenderer>();
        renderer.renderMode = ParticleSystemRenderMode.Mesh;      // 真 3D 棱角碎片（替换拉伸贴片）
        renderer.SetMeshes(BuildShardMeshes());

        // ★ 2026-10-23 实机修复：着色器必须**在 Resources 里**才能进包。
        //   原实现 Shader.Find("Custom/GlassShardRim") 在实机返回 null（没有材质引用、不在 Always Included），
        //   new Material(null) 抛 ArgumentNullException ⇒ 失衡慢放/处决整条链被炸断。
        //   现在 shader 放在 Assets/Resources/VFX/GlassShardRim.shader，Resources.Load 保证进包；
        //   再兜底两级内置着色器，任何情况下都不让 new Material 拿到 null。
        Shader glassShader = Resources.Load<Shader>("VFX/GlassShardRim");
        if (glassShader == null) glassShader = Shader.Find("Custom/GlassShardRim");
        if (glassShader == null) glassShader = Shader.Find("Universal Render Pipeline/Unlit");
        if (glassShader == null) glassShader = Shader.Find("Sprites/Default");
        if (glassShader == null)
        {
            Debug.LogWarning("[BossAI] 玻璃碎片着色器缺失：跳过碎片特效（不影响慢放/处决）");
            return;
        }
        renderer.material = new Material(glassShader);

        ps.Play();
        StartCoroutine(DestroyGlassShardsRoutine(go));
    }

    // 碎片网格只建一次（静态缓存，域名重载时自动重建）
    private static Mesh[] _shardMeshCache;

    /// <summary>
    /// 程序生成 4 种带棱角的玻璃碎片网格（不规则细长多边形、薄面），
    /// 单位高度约 1，实际大小由粒子 startSize 缩放；Mesh 模式下每颗粒子随机取一种。
    /// </summary>
    private Mesh[] BuildShardMeshes()
    {
        if (_shardMeshCache != null) return _shardMeshCache;
        var variants = new System.Collections.Generic.List<Vector3[]>()
        {
            new Vector3[] { new Vector3(0f, 0.5f, 0f), new Vector3(-0.13f, -0.5f, 0.03f), new Vector3(0.15f, -0.32f, -0.03f) },
            new Vector3[] { new Vector3(0.06f, 0.5f, 0f), new Vector3(-0.14f, -0.25f, 0f), new Vector3(0.02f, -0.5f, 0.04f), new Vector3(0.16f, -0.15f, -0.03f) },
            new Vector3[] { new Vector3(-0.08f, 0.5f, 0.02f), new Vector3(0.12f, -0.1f, -0.02f), new Vector3(-0.03f, -0.5f, 0f) },
            new Vector3[] { new Vector3(0f, 0.45f, 0.03f), new Vector3(-0.16f, -0.05f, 0f), new Vector3(0f, -0.2f, 0.02f), new Vector3(0.18f, -0.5f, -0.03f) }
        };
        var meshes = new Mesh[variants.Count];
        for (int i = 0; i < variants.Count; i++)
        {
            var v = variants[i];
            var m = new Mesh { name = "GlassShard" + i };
            var tris = new int[(v.Length - 2) * 3];
            for (int t = 0; t < v.Length - 2; t++)
            {
                tris[t * 3] = 0;
                tris[t * 3 + 1] = t + 1;
                tris[t * 3 + 2] = t + 2;
            }
            m.vertices = v;
            m.triangles = tris;
            m.RecalculateNormals();
            meshes[i] = m;
        }
        _shardMeshCache = meshes;
        return meshes;
    }

    private IEnumerator DestroyGlassShardsRoutine(GameObject go)
    {
        // 真实时间 2.5s：慢放 1s（碎片只走了 0.1s 游戏时间）+ 恢复后剩余游戏时长，足够播完再清理
        yield return new WaitForSecondsRealtime(2.5f);
        if (go != null) Destroy(go);
    }

    // ===== 失衡序列轮换（失衡期不再冻结站桩）=====

    /// <summary>
    /// 失衡序列轮换：BossPhase 的「失衡序列」优先，缺失时用 BossAI Sheet 键 imbalanceSequence
    /// （逗号分隔招式ID；键也缺失时代码默认 spike,focus）。2026-10-18 起 whirl 不在序列里
    /// （用户口径：失衡期禁钢铁旋风），defense 即使配了也会被 IsSkillForbiddenDuringImbalance 跳过（禁滑步）。
    /// 等失衡冲击慢放演出结束（timeScale 回 1）后开始，按序循环出招：
    /// 单项播完或被玩家命中打断（PlayImbalanceHitReaction 四向受击）都推进下一轮替项；
    /// 失衡结束（Update 顶部强韧度归位边沿）序列自然退出，正常权重决策接管。
    /// 无视冷却与距离档位门禁——失衡期冷却推进代码在早退分支之后根本不流动，查冷却会卡死轮换；
    /// StartCombo1/StartDefense 写冷却字段属可接受副作用。轮替索引独立于正常权重池抽取。
    /// 协程在组件被压制禁用后仍会继续跑（Unity 协程特性）——每个等待步骤都守卫
    /// （压制/失衡结束/animator 空/受击打断即让位），照 HitRecoveryRoutine 的守卫口径。
    /// </summary>
    private IEnumerator ImbalanceSequenceRoutine()
    {
        try
        {
            // 等慢放演出结束：0.1x 1s 真实时间，期间不轮换（协程每帧照常醒，只做守卫检查）
            while (Time.timeScale < 0.99f)
            {
                if (!IsImbalanceSequenceAlive()) yield break;
                yield return null;
            }

            while (imbalanceTimer > 0f)
            {
                if (!IsImbalanceSequenceAlive()) yield break;

                // 失衡入场受击（不可打断）：先等它播完再开始轮换（用户口径 2026-10-18）
                if (imbalanceEntryHurtLock)
                {
                    yield return WaitImbalanceEntryHurtDone();
                    if (!IsImbalanceSequenceAlive()) yield break;
                    continue;
                }

                // 被命中打断：等四向受击播完（Hit→Idle 出边），推进轮替后直接出下一项
                if (imbalanceInterrupted)
                {
                    yield return WaitImbalanceHitReactionDone();
                    if (!IsImbalanceSequenceAlive()) yield break;
                    imbalanceInterrupted = false;
                    AdvanceImbalanceRotation();
                    continue;
                }

                // 玩家拉开超过远距阈值：快步接近（不占轮替项）
                if (PlayerRef != null &&
                    Vector3.Distance(transform.position, PlayerRef.position) > farDistance)
                {
                    yield return ImbalanceApproachRoutine();
                    if (!IsImbalanceSequenceAlive()) yield break;
                    if (imbalanceInterrupted) continue; // 接近途中被打 → 循环顶部统一"等受击+推进"
                }

                string skill = CurrentImbalanceSequenceItem();
                if (skill == null) yield break; // 配表为空：无可轮换，保持不动等失衡结束

                // 出招前置（清参→送回慢步→面向玩家→发招）：途中被打即让位给循环顶部
                yield return ImbalancePrepAndStartRoutine(skill);
                if (!IsImbalanceSequenceAlive()) yield break;
                if (imbalanceInterrupted) continue;

                // 等当前项播完/被打断（打断不在这里推进：循环顶部等受击播完后统一推进）
                yield return WaitImbalanceItemDone(skill);
                if (!IsImbalanceSequenceAlive()) yield break;
                if (!imbalanceInterrupted)
                {
                    AdvanceImbalanceRotation(); // 自然播完 → 下一项
                }
            }
        }
        finally
        {
            imbalanceSequenceRoutine = null;
        }
    }

    /// <summary>失衡序列存活判定：失衡未结束（本地计时与 Poise 双确认）+ 未被压制 + animator 可用。</summary>
    private bool IsImbalanceSequenceAlive()
    {
        return imbalanceTimer > 0f
            && !suppressed
            && !IsBossDead
            && animator != null
            && (bossPoise == null || bossPoise.IsImbalanced);
    }

    private string CurrentImbalanceSequenceItem()
    {
        var seq = ActiveImbalanceSequence;
        if (seq == null || seq.Count == 0) return null;
        // 失衡期禁播项（禁止滑步：defense 入场是 Slide_B）直接跳过，轮替索引顺势前移
        for (int i = 0; i < seq.Count; i++)
        {
            int idx = (imbalanceRotationIndex + i) % seq.Count;
            if (IsSkillForbiddenDuringImbalance(seq[idx])) continue;
            imbalanceRotationIndex = idx;
            return seq[idx];
        }
        return null;
    }

    private void AdvanceImbalanceRotation()
    {
        var seq = ActiveImbalanceSequence;
        if (seq == null || seq.Count == 0) return;
        imbalanceRotationIndex = (imbalanceRotationIndex + 1) % seq.Count;
    }

    /// <summary>
    /// 单项出招前置：清发招参数 → 送回慢步（受击→Idle/连段/防御态直接设发招参数发不出去，
    /// 出招边全挂 SlowWalk，照 HitRecoveryRoutine 步骤3 的写法）→ 面向玩家（失衡期 Update
    /// 的转向逻辑被早退跳过）→ 发招（复用正常 Start 入口，无视冷却/距离门禁）。
    /// </summary>
    private IEnumerator ImbalancePrepAndStartRoutine(string skill)
    {
        // 等一帧再 Play：同帧 Play 会被吞（状态机未评估）
        yield return null;
        if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;

        // 清发招参数残留（防上一项的 comboSelect/触发器在送回慢步瞬间自发招）
        ClearMoveParams();

        if (!IsSlowWalking())
        {
            animator.Play(SlowWalkLeftHash, 0, 0f);
            float t = 0f;
            while (!IsSlowWalking())
            {
                if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;
                t += Time.deltaTime;
                if (t >= 1.5f) break; // 超时兜底：不强求，继续尝试发招
                yield return null;
            }
            // 落地慢步的状态切换照常走一遍（含落地清参），同时刷新 prevStateHash——
            // 否则发招后等招式状态时，首次 CheckAttackStartTurn 会把 SlowWalk 当新落地
            // 清掉刚设的 comboSelect，导致招式发不出去、轮换空转
            CheckAttackStartTurn();
        }

        // 面向玩家（复用正常转身；转不到位也出招——角度不适导致的落空是正常的）
        float turn = 0f;
        while (PlayerRef != null && !IsFacingPlayer(out _))
        {
            if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;
            TurnTowardPlayer(Time.deltaTime);
            turn += Time.deltaTime;
            if (turn >= 2.5f) break;
            yield return null;
        }

        switch (skill)
        {
            case "combo1": StartCombo1(); break;
            case "defense": StartDefense(); break;
            case "spike": StartSpike(); break;
            case "jump": StartJumpAttack(); break;
            case "whirl": StartWhirlwind(); break;
            case "focus": StartFocusR(); break;
            default: StartCombo1(); break; // 未知招式ID兜底普攻
        }
        if (debugDecision)
        {
            Debug.Log($"[BossAI][失衡序列] 出招 {skill}（轮替 #{imbalanceRotationIndex}，剩余 {imbalanceTimer:0.0}s）");
        }
    }

    /// <summary>
    /// 失衡期接近：送回慢步后发起 Approach（跑步 root motion 位移由 OnAnimatorMove 应用，
    /// 与 Update 流程无关），每帧自行转向玩家（失衡期 Update 的转向被早退跳过）。
    /// 落回慢步（接近兜底）但还没进范围就再次发起，直到进入 farDistance 内。不占轮替项。
    /// </summary>
    private IEnumerator ImbalanceApproachRoutine()
    {
        yield return null;
        if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;

        ClearMoveParams();
        if (!IsSlowWalking())
        {
            animator.Play(SlowWalkLeftHash, 0, 0f);
            float t0 = 0f;
            while (!IsSlowWalking())
            {
                if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;
                t0 += Time.deltaTime;
                if (t0 >= 1.5f) break;
                yield return null;
            }
        }
        StartApproach();

        while (IsImbalanceSequenceAlive() && !imbalanceInterrupted)
        {
            if (PlayerRef == null) yield break;
            float dist = Vector3.Distance(transform.position, PlayerRef.position);
            if (dist <= farDistance) yield break; // 已进范围：回主循环出招

            CheckAttackStartTurn(); // 接近落地清参等状态切换副作用照常维护
            TurnTowardPlayer(Time.deltaTime);
            if (IsSlowWalking() && animator.GetInteger(comboSelectHash) != 2)
            {
                StartApproach(); // 接近兜底落回慢步但还没进范围：再次发起
            }
            yield return null;
        }
    }

    /// <summary>
    /// 等单项播完：先等进入该招式状态（发招参数被消费需要过渡时间），再等离开
    /// （连续 3 帧确认，防过渡期误判）。被打断（受击）即让位，由主循环统一推进。
    /// 未知招式ID没有状态映射 → 等超时按"播完"推进（约 2s 停顿后下一项）。
    /// </summary>
    private IEnumerator WaitImbalanceItemDone(string skill)
    {
        var defense = skill == "defense" ? GetComponent<BossDefenseController>() : null;
        float t = 0f;
        // 等进入招式状态
        while (!IsImbalanceItemStateActive(skill, defense))
        {
            if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;
            CheckAttackStartTurn();
            t += Time.deltaTime;
            if (t >= (skill == "defense" ? 3f : 2f)) break; // 超时：按播完处理，防卡死
            yield return null;
        }
        // 等离开招式状态（播完回慢步/收盾）
        int outFrames = 0;
        t = 0f;
        while (true)
        {
            if (!IsImbalanceSequenceAlive() || imbalanceInterrupted) yield break;
            CheckAttackStartTurn();
            if (!IsImbalanceItemStateActive(skill, defense))
            {
                outFrames++;
                if (outFrames >= 3) yield break; // 已回慢步/收盾：播完
            }
            else
            {
                outFrames = 0;
            }
            t += Time.deltaTime;
            if (t >= 12f) yield break; // 单项兜底上限（防御 4s 循环/整条连段链都够）
            yield return null;
        }
    }

    /// <summary>当前状态是否属于该轮替项的招式状态（jump 等未映射招式返回 false，靠超时推进）。</summary>
    private bool IsImbalanceItemStateActive(string skill, BossDefenseController defense)
    {
        if (animator == null) return false;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        switch (skill)
        {
            case "combo1":
                return h == Combo1Attack01Hash || h == Combo1Attack02Hash
                    || h == Combo1Attack03Hash || h == Combo1Attack08Hash;
            case "defense":
                return defense != null && defense.IsInDefenseState();
            case "spike":
                return h == SpikeAttack11Hash || h == TurnBackExecution2Hash;
            case "whirl":
                return h == PickAndSlashHash || h == WhirlStartHash
                    || h == WhirlLoopHash || h == WhirlEndHash;
            case "focus":
                return h == FocusRAttack02Hash || h == FocusRAttack08Hash;
            default:
                return false;
        }
    }

    /// <summary>
    /// 等失衡受击反应播完：先等进入四向受击态（Play 下一帧才生效），再等离开
    /// （Hit→Idle 出边；受击中再被打会重启动画，超时兜底防卡死）。
    /// </summary>
    private IEnumerator WaitImbalanceHitReactionDone()
    {
        float t = 0f;
        while (!IsImbalanceHitState())
        {
            if (!IsImbalanceSequenceAlive()) yield break;
            t += Time.deltaTime;
            if (t >= 1f) break; // 没进受击态（异常）：按播完处理
            yield return null;
        }
        int outFrames = 0;
        t = 0f;
        while (true)
        {
            if (!IsImbalanceSequenceAlive()) yield break;
            if (!IsImbalanceHitState())
            {
                outFrames++;
                if (outFrames >= 3) yield break;
            }
            else
            {
                outFrames = 0;
            }
            t += Time.deltaTime;
            if (t >= 4f) yield break; // 反复被打重启受击动画：兜底
            yield return null;
        }
    }

    private bool IsImbalanceHitState()
    {
        if (animator == null) return false;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        return h == HitHash || h == HitBHash || h == HitLHash || h == HitRHash;
    }

    /// <summary>清发招参数残留（照 HitRecoveryRoutine 步骤3 的写法）。</summary>
    private void ClearMoveParams()
    {
        CancelPendingIntent();   // 清发招参数的同时丢弃走位意图
        animator.SetInteger(comboSelectHash, 0);
        animator.SetInteger(attackIndexHash, 0);
        animator.ResetTrigger(doSpikeHash);
        animator.ResetTrigger(doDefenseHash);
        animator.ResetTrigger(doWhirlwindHash);
        animator.ResetTrigger(doWhirlChainHash);
    }

    /// <summary>
    /// 失衡结束收尾：停在受击/待机态就把动画送回慢步（Hit 的出边是 Hit→Idle，Idle 无招式
    /// 出边且发招边全挂 SlowWalk——不送回，正常权重决策会在 Idle 里发死参数继续站桩）。
    /// 连段/防御等招式态不打断：自然播完回慢步后决策窗口恢复。
    /// </summary>
    private void RestoreSlowWalkAfterImbalance()
    {
        if (animator == null) return;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (h != IdleHash && h != HitHash && h != HitBHash && h != HitLHash && h != HitRHash) return;
        animator.Play(SlowWalkLeftHash, 0, 0f);
        ClearMoveParams();
        tickTimer = 0f;
        Debug.Log("[BossAI] 失衡结束收尾：送回战斗慢步");
    }

    /// <summary>
    /// 失衡窗口收口（幂等）：计时器清零 + 停失衡序列协程 + 把停在受击/待机态的动画送回慢步。
    /// 两个入口共用：① 本地倒计时走完；② Poise 侧失衡已结束。压制（处决/大招）期间本组件被禁用
    /// （DisableOne(this)，Update 不跑）+ suppressed 分支提前 return，imbalanceTimer 被冻结，
    /// 而 Poise 的倒计时照常走 → 释放后两者会差出一整段压制时长。
    /// 不收口就是"Poise 已结束但 AI 仍在失衡分支"的空转：不决策、不驱动慢步（慢走原地走）、
    /// 也不做收尾（停在背剑 Idle）——正是这次修的两个 BUG。
    /// </summary>
    private void EndImbalanceWindow()
    {
        imbalanceTimer = 0f;
        imbalanceInterrupted = false;
        ExitImbalanceEntryHurt();      // 入场受击锁收口（否则残留的锁会吞掉之后的受击重播）
        SetBlockerPush(true);          // 失衡结束：恢复角色推挤
        if (imbalanceSequenceRoutine != null)
        {
            StopCoroutine(imbalanceSequenceRoutine);
            imbalanceSequenceRoutine = null;
        }
        // 压制中 Animator 停机：任何 Play 都无意义（也不该改状态），动画收尾交给释放流程
        if (!suppressed) RestoreSlowWalkAfterImbalance();
    }

    /// <summary>
    /// 背剑 Idle 兜底（幂等）：进战后 BOSS 只可能经四向受击的自动出边落到战斗前 Idle
    /// （控制器里 Idle 是默认状态、没有任何招式出边，NoticePlayer 的 noticePlayer 触发器
    /// 是一次性的、永不重发）。恢复编排的 animator.Play 一旦被 Hit→Idle 的过渡吞掉，
    /// BOSS 就停在 Idle 里"决策但发不出招"——表现=回到战斗开始前的状态（未拔剑、大剑在背上）。
    /// 进战（首次进入战斗慢步）后连续 PreBattleIdleGrace 秒停在 Idle 即强制送回慢步；
    /// 正常流程永远走不到这里（Idle 只在开局拔刀链里出现，此时 battleStarted 仍为 false）。
    /// </summary>
    private void EnsureCombatStance()
    {
        if (animator == null || !battleStarted) return;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (h != IdleHash)
        {
            preBattleIdleTimer = 0f;
            return;
        }
        preBattleIdleTimer += Time.deltaTime;
        if (preBattleIdleTimer < PreBattleIdleGrace) return;
        preBattleIdleTimer = 0f;
        Debug.LogWarning("[BossAI] 兜底：进战后停在战斗前 Idle（背剑），强制送回战斗慢步");
        animator.Play(SlowWalkLeftHash, 0, 0f);
        ClearMoveParams();
        tickTimer = 0f;
    }

    // ===== 死亡终局（"无法死亡"永不复现的保证）=====

    /// <summary>死亡判定（终局口径）：isDead 或血量已归零（防 Die 流程被跳过的兜底）。</summary>
    private bool IsBossDead =>
        bossHealth != null && (bossHealth.IsDead() || bossHealth.GetCurrentHealth() <= 0);

    /// <summary>
    /// 死亡终局处理（幂等）：死亡 > 压制 > 失衡 > 一切行为。
    /// 立即生效的部分：停掉一切会拨动画的行为协程（受击恢复/失衡序列都会把尸体拉回慢步
    /// 出招），停突刺强瞄/招式瞄准（协程不查死亡，会继续拧尸体朝向），关攻击盒与攻击相关
    /// 脚本（死亡后收招事件不会再播，开着会继续伤人）。
    /// 死亡表现（播倒地）分两种时机（用户定稿口径）：
    /// - 非压制期死亡：立即播（EnsureDeathPresentation）。
    /// - 大招压制期死亡：尸体保持压制定格（animator 维持停机），等 ReleaseSuppression
    ///   完全结束后才播倒地——StartDeathPresentation 的 suppressed 条件 + 释放闸门保证。
    /// </summary>
    private void HandleDeathTerminalState()
    {
        if (deathTerminalHandled) return;
        deathTerminalHandled = true;
        // 空中攻击：先落地收口（恢复重力/强韧度/旋转令牌、隐藏提示），再走死亡表现
        if (airAttackCtrl != null) airAttackCtrl.CancelImmediate("death");
        Debug.Log("[BossAI] 死亡终局守卫生效：冻结全部行为，任何流程不得把 BOSS 拉回战斗");
        StopRecoveryRoutine();
        ExitImbalanceEntryHurt();   // 失衡入场受击锁收口（尸体不再重播受击）
        if (imbalanceSequenceRoutine != null)
        {
            StopCoroutine(imbalanceSequenceRoutine);
            imbalanceSequenceRoutine = null;
        }
        if (spikeAimCoroutine != null)
        {
            StopCoroutine(spikeAimCoroutine);
            spikeAimCoroutine = null;
        }
        StopAttackStrongAim();   // 攻击期强力瞄准：死亡立即收口（尸体会被拧朝向）
        suppressAnimRotation = false;
        var comboEvents = GetComponent<GreatSwordComboEvents>();
        if (comboEvents != null) comboEvents.StopAim();
        // 突刺穿体残留：死亡可能发生在突刺中，碰撞体/Ignore 对必须复原
        SetSpikePassThrough(false);
        // 攻击相关脚本直接关闭（不进压制还原清单——死亡是永久的，没有"还原"）
        DisableBossBehaviour("GreatSwordComboEvents");
        DisableBossBehaviour("IfSlashBackAfterAttack");
        DisableBossBehaviour("BossDefenseController");
        DisableBossBehaviour("NoticePlayer");
        foreach (var hb in GetComponentsInChildren<Script.Base.Hitbox.HitboxController>(true))
        {
            if (hb != null) hb.enabled = false;
        }
        // 碰撞体全关（受击盒/攻击盒/阻挡胶囊）：尸体不可被命中、不再伤人、不推挤玩家
        // ⚠ 2026-10-22：CharacterController 必须**保留启用**。它是 Collider 的子类，一起关掉会连带
        //   让玩家 CharacterBlocker.BlockCharacters 把尸体整条跳过（那边靠 otherController.enabled 判定），
        //   于是「处决打死 BOSS 后玩家可以站进尸体里」。玩家 CC 与 BOSS CC 之间本来就不互撞，
        //   尸体唯一还能把玩家拦在体外的就是这条 CC 判定（配合 CharacterBlocker 的 0.5m 最小距离）。
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            if (col == null || !col.enabled) continue;
            if (col is CharacterController) continue;   // 玩家侧阻挡判定依赖它，保留
            col.enabled = false;
        }
        // 尸体自己的 CharacterBlocker 停掉：它不该再推挤自己，也不该去顶玩家
        var corpseBlocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (corpseBlocker != null) corpseBlocker.enabled = false;
        // 死亡表现：压制期内不出尸（维持压制定格到 ReleaseSuppression），其余时机立即播
        if (!suppressed) StartDeathPresentation();
    }

    /// <summary>启动死亡表现（幂等）：非压制死亡由终局处理直接调；压制期死亡由 ReleaseSuppression 调。</summary>
    private void StartDeathPresentation()
    {
        if (deathPresentationStarted) return;
        deathPresentationStarted = true;
        StartCoroutine(EnsureDeathPresentationRoutine());
    }

    /// <summary>按类型名直接禁用本物体上的行为脚本（死亡终局专用，不记录还原状态）。</summary>
    private void DisableBossBehaviour(string typeName)
    {
        var b = BehOnSelf(typeName);
        if (b != null) b.enabled = false;
    }

    /// <summary>
    /// 死亡表现：恢复 Animator（压制期间被停机）并直接 Play Die 状态——不依赖
    /// SetTrigger 存活（停机动画机上设的触发器可能被吞/被恢复流程的 Play 顶掉）。
    /// 停机后同帧 Play 会被吞，先等一帧再播，并防御性重试确认入站。
    /// </summary>
    private IEnumerator EnsureDeathPresentationRoutine()
    {
        if (animator == null) yield break;
        bool wasDisabled = !animator.enabled;
        animator.enabled = true;
        animator.speed = 1f;
        if (wasDisabled) yield return null; // 停机后同帧 Play 会被吞（照 ReleaseSuppression 口径）
        animator.Play(DieStateHash, 0, 0f);
        for (int i = 0; i < 2; i++)
        {
            yield return null;
            if (animator == null) yield break;
            if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash == DieStateHash) yield break;
            animator.Play(DieStateHash, 0, 0f); // 入站失败（过渡占用等）：重试
        }
    }

    /// <summary>
    /// 死亡终局看门狗：Start 启动，任一帧发现血量归零/已死亡即执行死亡终局并退出。
    /// 独立于 Update 与组件启用状态（被禁用组件的协程照跑）——压制期间死亡、
    /// 未来任何忘记查死亡的流程，都越不过这条线。
    /// </summary>
    private IEnumerator DeathTerminalWatchdog()
    {
        while (!IsBossDead) yield return null;
        HandleDeathTerminalState();
    }

    // ===== AI 压制（大招演出：直接停止播放当前动画 + 禁用攻击相关脚本，直到 ReleaseSuppression）=====
    private bool suppressed;
    /// <summary>压制中（大招演出）——演出期间 Animator 停机、攻击脚本关闭。</summary>
    public bool IsSuppressed => suppressed;

    // 压制期间被关掉的组件/碰撞体，连同它们原本的状态一起记录，释放时逐个还原（不写死 true）
    private readonly System.Collections.Generic.List<Behaviour> suppressedBehaviours = new System.Collections.Generic.List<Behaviour>();
    private readonly System.Collections.Generic.List<bool> suppressedBehaviourStates = new System.Collections.Generic.List<bool>();
    private readonly System.Collections.Generic.List<Collider> suppressedAttackCols = new System.Collections.Generic.List<Collider>();
    private readonly System.Collections.Generic.List<bool> suppressedAttackColStates = new System.Collections.Generic.List<bool>();

    /// <summary>按类型名取组件（避免命名空间依赖），只在同物体上找。</summary>
    private Behaviour BehOnSelf(string typeName)
    {
        var c = GetComponent(typeName);
        return c as Behaviour;
    }

    private void DisableOne(Behaviour b)
    {
        if (b == null || !b.enabled) return;   // 本来就关着的不动，避免释放时错误地打开
        suppressedBehaviours.Add(b);
        suppressedBehaviourStates.Add(true);
        b.enabled = false;
    }

    /// <summary>
    /// 压制开始：
    /// ① 停止播放当前动画——Animator 停机：状态机不推进、动画事件不消费、根运动不产生，
    ///    网格保持最后一帧姿态（视觉定格）。比 speed=0 更彻底：半截攻击不可能自己挥完并出伤。
    /// ② 禁用攻击相关脚本与攻击盒（受击盒 Hurtbox 保持开启，否则大招打不到 BOSS）。
    /// </summary>
    public void SuppressAI()
    {
        if (suppressed) return;
        if (IsBossDead) return; // 死亡终局：不给尸体上压制（死亡 > 压制）
        // 空中攻击：先落地收口（立刻落地、恢复重力/强韧度/旋转令牌、隐藏提示），再走原压制流程
        if (airAttackCtrl != null) airAttackCtrl.CancelImmediate("suppress");
        CancelPendingIntent();   // 压制接管：丢弃走位意图
        suppressed = true;
        suppressedBehaviours.Clear();
        suppressedBehaviourStates.Clear();
        suppressedAttackCols.Clear();
        suppressedAttackColStates.Clear();

        // 失衡倒计时不暂停（2026-10-14 数值方案）：压制只冻结 BOSS 动作，失衡窗口照常倒数——
        // 这样大招伤害不会因"冻结易伤窗口"而在两档之间摇摆，收尾段也必然落在同一个窗口内。

        // 强韧度按当前状态归位（压制会打断一切招式，蓄力事件可能没播到归位事件）：
        // 仍在失衡窗口内 → 失衡期值 0（普攻可打断）；否则 → 常驻 1。
        // 旧写法硬写 1，会让处决/大招之后的失衡尾巴里普攻打不断，与「失衡后任意普攻都能打断」冲突。
        if (bossToughness != null)
            bossToughness.SyncToState(bossPoise != null && bossPoise.IsImbalanced);
        // 停掉在跑的受击恢复协程：压制期间 Animator 停机，旧协程醒来会抢在释放流程前拨动画
        StopRecoveryRoutine();
        // 失衡入场受击锁收口：压制是演出打断（不是被命中），不占用"入场受击不可打断"的锁——
        // 否则演出结束后锁还挂着，玩家打不出受击反馈（锁的语义只针对失衡触发那一次命中）
        ExitImbalanceEntryHurt();

        if (animator != null) animator.enabled = false;

        DisableOne(this);                                                       // 决策 Update/OnAnimatorMove 全停
        DisableOne(BehOnSelf("GreatSwordComboEvents"));                         // 招式 hitbox 开关的事件驱动
        DisableOne(BehOnSelf("IfSlashBackAfterAttack"));                        // 回身斩
        DisableOne(BehOnSelf("BossDefenseController"));                          // 防御/反击
        DisableOne(BehOnSelf("NoticePlayer"));                                  // 不再改变进战状态
        DisableOne(BehOnSelf("CharacterBlocker"));                              // 不再被推/推人
        DisableOne(BehOnSelf("GravityScript"));                                 // 坐标完全冻结
        DisableOne(BehOnSelf("BossAirAttackController"));                       // 空中序列已收口：压制期间不再推进
        foreach (var hb in GetComponentsInChildren<Script.Base.Hitbox.HitboxController>(true)) DisableOne(hb);
        int hurtLayer = LayerMask.NameToLayer("Hurtbox");
        foreach (var part in GetComponentsInChildren<Script.Base.Hitbox.HitboxPart>(true))
        {
            foreach (var col in part.GetComponents<Collider>())
            {
                // 只关攻击盒：Hurtbox 层（受击盒）保持开启，否则大招/队友攻击打不到 BOSS
                if (hurtLayer >= 0 && col.gameObject.layer == hurtLayer) continue;
                if (!col.enabled) continue;
                suppressedAttackCols.Add(col);
                suppressedAttackColStates.Add(true);
                col.enabled = false;
            }
        }
        Debug.Log("[BossAI] AI 压制开始：Animator 停机 + 关闭 " + suppressedBehaviours.Count
            + " 个脚本、" + suppressedAttackCols.Count + " 个攻击盒（Hurtbox 保持开启）");
    }

    /// <summary>
    /// 解除压制：还原 Animator 与所有被禁脚本 → 播一次受击动画（Hit）→ Hit 播完回到战斗慢步态，
    /// 之后就是完全正常的 AI 逻辑（决策/冷却/连段全按原状态表跑）。
    /// ⚠️ 不能只靠 Hit 的退出边：控制器里 Hit→**Idle**，而 NoticePlayer 的 noticePlayer 触发器是一次性的
    /// （`if (inBattle) return;` 永不重发），Idle 又没有任何招式出边——所以 Hit 播完必须手工送回 SlowWalk。
    /// </summary>
    public void ReleaseSuppression() => ReleaseSuppressionCore(HitHash);

    /// <summary>
    /// 演出结束释放压制（处决等）：与 ReleaseSuppression 完全同流程，唯一区别是
    /// 释放后播的受击动画按"攻击者（玩家）相对 BOSS 的方位"选四向之一——
    /// 玩家在背后处决 → 播背后受击（HitB），与失衡期 PlayImbalanceHitReaction 同一套方位判定。
    /// </summary>
    public void ReleaseSuppressionWithHitFrom(Vector3 attackerPos)
        => ReleaseSuppressionCore(ResolveHitHash(attackerPos));

    private void ReleaseSuppressionCore(int hitHash)
    {
        if (!suppressed) return;
        suppressed = false;
        tickTimer = 0f;

        // 死亡闸门：BOSS 在压制期间被打死 → 不还原任何行为脚本、不启动受击恢复，
        // 彻底堵死"尸体复活继续战斗"。此刻大招已完全结束 → 播倒地死亡（用户定稿口径：
        // 大招内死亡一律等大招完全结束再死，期间尸体保持压制定格）。
        if (IsBossDead)
        {
            suppressedAttackCols.Clear();
            suppressedAttackColStates.Clear();
            suppressedBehaviours.Clear();
            suppressedBehaviourStates.Clear();
            HandleDeathTerminalState();      // 幂等：看门狗在死亡瞬间已跑过则跳过
            StartDeathPresentation();        // 大招结束：现在才播倒地
            Debug.Log("[BossAI] 压制释放：BOSS 已在大招期间死亡，保持死亡终局并开始播放倒地");
            return;
        }

        for (int i = 0; i < suppressedAttackCols.Count; i++)
        {
            if (suppressedAttackCols[i] != null) suppressedAttackCols[i].enabled = suppressedAttackColStates[i];
        }
        suppressedAttackCols.Clear();
        suppressedAttackColStates.Clear();

        if (animator != null)
        {
            animator.enabled = true;
            animator.speed = 1f;   // 不沿用压制前的值（那可能是顿帧系统写进去的 0）
        }

        // 还原被禁组件：this 最后开，确保上面的还原在同一帧内一次性完成
        for (int i = 0; i < suppressedBehaviours.Count; i++)
        {
            if (suppressedBehaviours[i] != null) suppressedBehaviours[i].enabled = suppressedBehaviourStates[i];
        }
        suppressedBehaviours.Clear();
        suppressedBehaviourStates.Clear();

        // 与 SuppressAI 对称：失衡倒计时从未暂停，这里不再恢复（bossPoise 仍供其它分支读取）。

        // 受击动画改在协程里播：animator.enabled 同帧翻回 true 时状态机尚未评估，
        // 同帧 CrossFade 会被吞（handoff 排查要点 a）——先等一帧再播。
        // 存协程句柄：打断入口可停它，防双协程打架。
        StopRecoveryRoutine();
        recoveryRoutine = StartCoroutine(ResumeAIAfterHitRoutine(hitHash));
        Debug.Log("[BossAI] AI 压制释放：Animator 恢复+脚本还原，下一帧播受击动画（"
            + HitHashName(hitHash) + "）后回战斗态"
            + (imbalanceTimer > 0f
                ? "｜注意：正处于失衡硬直，还需 " + imbalanceTimer.ToString("0.0") + "s 才能行动（这是失衡机制，不是 AI 坏了）"
                : "｜无失衡硬直，受击播完即可正常出招"));
    }

    /// <summary>
    /// 大招后的两步强制恢复编排：每步显式 Play + 定时推进，不依赖自动过渡/状态检测
    /// （旧版"等离开 Hit 再 Play"的判据在 CrossFade 过渡期间会提前 break，Play 又可能被吞，
    /// 导致 BOSS 停在背剑 Idle）。任何一步被打断，下一步都会强制拉回正轨。
    /// 步骤：受击反应（1.17s）→ 战斗慢步 → 决策恢复。
    /// EquipAndTurnToPlayer 只在开局播（noticePlayer 触发），恢复流程不再插播。
    /// </summary>
    private IEnumerator ResumeAIAfterHitRoutine(int hitHash)
    {
        // 等一帧：让 animator.enabled=true 的状态机先完成一次评估，Play 才能被接住
        yield return null;
        if (animator == null) yield break;

        // 步骤 1：受击反应（默认 Hit_F 1.17s；处决释放等按方位传四向之一）
        animator.Play(hitHash, 0, 0f);
        Debug.Log("[BossAI][Recover] 步骤1 Play(" + HitHashName(hitHash) + ")");
        yield return new WaitForSeconds(1.2f);
        if (animator == null) yield break;

        // 步骤 2：战斗慢步（SlowWalk_Left）——决策窗口恢复。
        // Play 可能被 Hit→Idle 的自动出边吞掉（Hit 是 exitTime=1 的无条件过渡，与本步的 1.2s
        // 等待几乎同拍），吞掉就停在背剑 Idle（BUG）。确认真的落到慢步态，没落上就重试
        // ——照 EnsureDeathPresentationRoutine 的"Play 后确认入站"口径。
        animator.Play(SlowWalkLeftHash, 0, 0f);
        for (int i = 0; i < 3; i++)
        {
            yield return null;
            if (animator == null) yield break;
            if (IsSlowWalking()) break;
            animator.Play(SlowWalkLeftHash, 0, 0f);
        }
        animator.SetInteger(comboSelectHash, 0);
        animator.SetInteger(attackIndexHash, 0);
        animator.ResetTrigger(doSpikeHash);
        animator.ResetTrigger(doDefenseHash);
        animator.ResetTrigger(doWhirlwindHash);
        animator.ResetTrigger(doWhirlChainHash);
        tickTimer = 0f;
        recoveryRoutine = null; // 收尾清句柄：Update 失衡分支用它判断"恢复编排让位"重启失衡序列
        Debug.Log("[BossAI][Recover] 步骤2 Play(SlowWalk_Left)——AI 恢复正常决策");
    }

    /// <summary>
    /// 失衡期间的受击反应（无失衡动画资产，用四向受击代替失衡姿态）：
    /// 按攻击者相对 BOSS 朝向的方位（前/后/左/右）播放对应受击动画。
    /// 失衡中每次被命中都调——BOSS 被连续打懵的观感。
    /// </summary>
    public void PlayImbalanceHitReaction(Vector3 attackerPos)
    {
        if (animator == null || !bossPoise.IsImbalanced) return;
        // 失衡入场受击不可打断（用户口径 2026-10-18）：锁定期内命中不重播，等它播完再恢复正常打断
        if (imbalanceEntryHurtLock) return;
        int hash = ResolveHitHash(attackerPos);
        imbalanceInterrupted = true; // 受击即"打断"：失衡序列等本反应播完后推进下一轮替项
        animator.Play(hash, 0, 0f);
    }

    /// <summary>
    /// 攻击者相对 BOSS 朝向的方位（前/后/左/右）→ 四向受击状态哈希。
    /// 失衡期受击、冲击力打断、处决释放后的受击共用同一套判定。
    /// </summary>
    private int ResolveHitHash(Vector3 attackerPos)
    {
        Vector3 local = transform.InverseTransformPoint(attackerPos);
        if (Mathf.Abs(local.z) >= Mathf.Abs(local.x))
            return local.z >= 0f ? HitHash : HitBHash;      // 攻击来自前/后
        return local.x >= 0f ? HitRHash : HitLHash;          // 攻击来自右/左
    }

    /// <summary>四向受击状态哈希 → 名称（日志用）。</summary>
    private static string HitHashName(int hash)
    {
        if (hash == HitBHash) return "HitB";
        if (hash == HitLHash) return "HitL";
        if (hash == HitRHash) return "HitR";
        return "Hit";
    }

    // ===== 冲击力/强韧度打断系统（玩家命中侧调用） =====

    /// <summary>
    /// 打断入口：玩家攻击命中 BOSS 时由 CombatHandler 调用，按优先级分派（裁决1-4 落实处）：
        /// ① 失衡分支（含本次命中刚触发的）：仅播四向受击——失衡序列轮换接管一切
        ///    （受击即"打断"当前轮替项），不启动恢复协程、不改强韧度
        ///    （失衡期 0，结束时由 Update 边沿归位）。门槛已在上方强韧度判定过。
    /// ② 守卫：大招压制中 return（Animator 停机，任何打断表现都无意义）。
    /// ③ 破防分支：impact > toughness 且防御中（Defense_Loop/Defense_Hit）→ BreakDefense，
    ///    无需绕后；Defense_Broken 即受击表现，正面格挡计数/循环计时由防御控制器 Update 复位。
    /// ④ 受击分支：impact > toughness → 停瞄准协程（受击期间不能继续转向）→ 强韧度归位常驻值
    ///    → 停旧恢复协程 → 按方位播受击 → 启动新恢复协程。
    /// </summary>
    public void InterruptForHit(Vector3 attackerPos, float impact)
    {
        if (animator == null) return;
        if (IsBossDead) return; // 死亡终局：尸体不产生任何打断反应
        // ⚠ 受击【不】取消走位意图：动作游戏里挨打是常态，一挨打就清空会让"为放某招而走位"100%失败
        //   （实测意图成功率 0/5）。受击时 BossAIController.Update 不再累计意图计时（自动暂停），
        //   回到决策窗口后继续走。只有失衡 / 压制 / 超时 / 招式不可用才真正放弃。
        float toughness = bossToughness != null ? bossToughness.CurrentToughness : 1f;

        // 守卫：压制中不产生任何打断
        if (suppressed) return;

        // 强韧度门槛先判（2026-10-23 用户口径，四个格子）：
        // 普攻 impact=1、突刺 impact=3；
        //   常驻基础 1      → 普攻 1>1 不成立（打不断）、突刺 3>1 能打断；
        //   常驻蓄力 1+2=3  → 突刺 3>3 不成立（蓄力打不断）；
        //   失衡基础 0      → 普攻 1>0 能打断（失衡后任意普攻都能断）；
        //   失衡蓄力 0+2=2  → 普攻打不断、突刺 3>2 能打断蓄力招式。
        // 必须放在“失衡分支”之前，否则失衡期会把蓄力加成完全绕过。
        if (impact <= toughness) return;

        // 失衡分支（含刚触发）：PlayImbalanceHitReaction 内部自带 IsImbalanced 校验
        if (bossPoise != null && bossPoise.IsImbalanced)
        {
            // 空中失衡：触发失衡的那一击不播 Hit，否则会立刻盖掉"倒地"动画（用户 2026-10-20）；
            // 之后的受击照常覆盖（Hit 播完再回到倒地/起身，见 BossAirAttackController.ResumeAfterHit）。
            if (airAttackCtrl != null && airAttackCtrl.ConsumeImbalanceEntryHit()) return;
            PlayImbalanceHitReaction(attackerPos);
            return;
        }

        // 破防分支：防御中直接破防（裁决2）
        var defense = GetComponent<BossDefenseController>();
        if (defense != null && defense.IsInDefenseState())
        {
            defense.BreakDefense();
            return;
        }

        // 空中攻击被打断（空中强韧度 99，理论上只有远超 99 的冲击力能走到这里）：
        // 先落地收口（恢复重力/强韧度/旋转令牌），再播下面的受击动画
        if (airAttackCtrl != null && airAttackCtrl.IsAirborne) airAttackCtrl.CancelImmediate("hit");

        // 受击分支：停突刺强瞄协程（照 spikeAim 的 suppressed 检查模式）并交还旋转抑制；
        // 穿体/CC 复位不在这里做——由状态切离时 CheckAttackStartTurn 的 SetSpikePassThrough 自动复位
        if (spikeAimCoroutine != null)
        {
            StopCoroutine(spikeAimCoroutine);
            spikeAimCoroutine = null;
        }
        StopAttackStrongAim();   // 攻击期强力瞄准：受击打断立即收口（不然会继续拧朝向）
        suppressAnimRotation = false;
        // 招式瞄准协程（GreatSwordComboEvents.AimAtPlayer）无打断检查，必须显式停，
        // 否则受击动画期间继续 Slerp 转向
        var comboEvents = GetComponent<GreatSwordComboEvents>();
        if (comboEvents != null) comboEvents.StopAim();

        // 强韧度归位常驻 1：被打断即离开原招式（能走到这里说明不在失衡窗口，失衡分支已提前 return），
        // 不依赖后续动画事件恢复；蓄力加成同时被清掉
        if (bossToughness != null) bossToughness.ResetToDefault();

        // 停掉在跑的旧恢复协程（含压制释放的 ResumeAIAfterHitRoutine，防双协程打架）
        StopRecoveryRoutine();

        // 按方位播受击（前/后/左/右），从头播放（受击中再被打 → 重播受击）
        int hash = ResolveHitHash(attackerPos);
        animator.Play(hash, 0, 0f);
        Debug.Log("[BossAI] 打断受击：impact " + impact.ToString("0.0") + " > 强韧度 " + toughness.ToString("0.0")
            + "，播 " + HitHashName(hash));

        recoveryRoutine = StartCoroutine(HitRecoveryRoutine());
    }

    /// <summary>停止在跑的受击恢复协程（打断/失衡/压制入口调用，防双协程打架）。</summary>
    private void StopRecoveryRoutine()
    {
        if (recoveryRoutine != null)
        {
            StopCoroutine(recoveryRoutine);
            recoveryRoutine = null;
        }
    }

    /// <summary>
    /// 打断后的受击恢复编排（照 ResumeAIAfterHitRoutine 模式，每步 Play 前补失衡/压制守卫）：
    /// 等受击动画（hitReactDuration）→ 战斗慢步 + 清发招参数。
    /// EquipAndTurnToPlayer 只在开局播（noticePlayer 触发），恢复流程不再插播。
    /// 任一步发现失衡/压制即 yield break 让位——失衡序列/压制接管，恢复编排由失衡结束
    /// 边沿或释放流程接手。Hit 的出边是 Hit→Idle，由本协程接管送回 SlowWalk（Idle 无招式出边）。
    /// </summary>
    private IEnumerator HitRecoveryRoutine()
    {
        // 等一帧：Play 从下一帧生效，同帧接着 Play 会被吞
        yield return null;
        if (animator == null) yield break;
        if (bossPoise != null && bossPoise.IsImbalanced) yield break;
        if (suppressed) yield break;

        // 步骤 1：受击动画播放窗口（受击中再被打会重启本协程，旧的自然作废）
        yield return new WaitForSeconds(hitReactDuration);
        if (animator == null) yield break;
        if (bossPoise != null && bossPoise.IsImbalanced) yield break;
        if (suppressed) yield break;

        // 步骤 2：战斗慢步（SlowWalk_Left）——决策窗口恢复 + 清发招参数残留。
        // 与 ResumeAIAfterHitRoutine 同款：确认真的落到慢步态（Play 可能被 Hit→Idle 的
        // 自动出边吞掉），没落上就重试，避免停在背剑 Idle。
        animator.Play(SlowWalkLeftHash, 0, 0f);
        for (int i = 0; i < 3; i++)
        {
            yield return null;
            if (animator == null) yield break;
            if (IsSlowWalking()) break;
            animator.Play(SlowWalkLeftHash, 0, 0f);
        }
        animator.SetInteger(comboSelectHash, 0);
        animator.SetInteger(attackIndexHash, 0);
        animator.ResetTrigger(doSpikeHash);
        animator.ResetTrigger(doDefenseHash);
        animator.ResetTrigger(doWhirlwindHash);
        animator.ResetTrigger(doWhirlChainHash);
        tickTimer = 0f;
        recoveryRoutine = null;
    }

    private void Start()
    {
        StartDecisionLog();   // 决策日志探针（写 Probe/BossAILog/），必须在所有 Awake 之后

        if (bossHealth != null)
        {
            bossHealth.OnHealthChanged.AddListener(OnBossDamaged);
        }

        // 失衡无法行动：订阅 BattleAttributes 物体上 Poise 的 OnImbalance（削韧满触发）
        bossPoise = GetComponentInChildren<Script.Base.BattleAttribute.Poise>();
        if (bossPoise != null)
        {
            bossPoise.OnImbalance.AddListener(OnImbalanceTriggered);
        }
        else
        {
            Debug.LogWarning("[BossAI] 未找到 Poise 组件（失衡不可用）");
        }

        // 强韧度：与 Poise/Health 同挂 BattleAttributes 物体（冲击力/强韧度打断系统）
        bossToughness = GetComponentInChildren<Script.Base.BattleAttribute.BossToughness>();
        if (bossToughness == null)
        {
            Debug.LogWarning("[BossAI] 未找到 BossToughness 组件（打断系统按默认强韧度 1 处理）");
        }

        // 死亡终局看门狗：独立于 Update 与组件启用状态（被禁用组件的协程照跑），
        // 任何时刻血量归零都会被执行死亡终局——"无法死亡"永不复现的兜底。
        StartCoroutine(DeathTerminalWatchdog());

        // DEBUG 场景：勾选后 BOSS 开局被拉到玩家面前 6m（测试站位）
        if (debugScene && PlayerRef != null)
        {
            Vector3 toPlayer = PlayerRef.position - transform.position;
            toPlayer.y = 0f;
            if (toPlayer.sqrMagnitude > 0.01f)
            {
                Vector3 targetPos = PlayerRef.position - toPlayer.normalized * 6f;
                targetPos.y = transform.position.y;
                transform.position = targetPos;
            }
        }

    }

    /// <summary>
    /// 懒加载玩家引用：玩家可能初始处于禁用状态（Start 时 FindGameObjectWithTag 拿不到），
    /// 因此在需要时才获取。
    /// </summary>
    private Transform PlayerRef
    {
        get
        {
            if (player == null)
            {
                var go = GameObject.FindGameObjectWithTag("Player");
                if (go != null) player = go.transform;
            }
            return player;
        }
    }


    private void OnDisable()
    {
        // 失衡慢放协程会随组件禁用一起停：若停在半路，timeScale 会永久卡在 0.1（实机表现＝全局变慢），
        // imbalanceImpactActive 也会永久 true（处决窗口永不开）。这里兜底复位。
        if (imbalanceImpactActive || imbalanceSlowMoRoutine != null)
        {
            if (imbalanceSlowMoRoutine != null) StopCoroutine(imbalanceSlowMoRoutine);
            imbalanceSlowMoRoutine = null;
            imbalanceImpactActive = false;
            if (Time.timeScale < 1f) Time.timeScale = 1f;
            Debug.LogWarning("[BossAI] 失衡慢放被组件禁用打断：已复位 timeScale / imbalanceImpactActive");
        }
    }

    private void OnDestroy()
    {
        if (bossHealth != null) bossHealth.OnHealthChanged.RemoveListener(OnBossDamaged);
        if (Time.timeScale != 1f) Time.timeScale = 1f; // 兜底（与防御控制器共同维护）
        // 兜底：销毁时若突刺穿体仍生效，恢复碰撞（防止销毁/重载后残留）
        SetSpikePassThrough(false);
    }

    /// <summary>
    /// 减冷却条件检测（每帧调用）：条件由假变真（边沿触发）时，对应招式冷却一次性减少。
    private void Update()
    {
        LogStateTick();         // 状态切换探针（先于所有早退分支，保证状态轨迹完整）
        PollBalanceTelemetry(); // 数值实测日志（放在死亡守卫之前：死亡那一刻也留一行）

        // ===== 死亡终局守卫：死亡 > 压制 > 失衡 > 一切行为 =====
        // 血量归零或已死亡：冻结全部决策/转向/序列，任何恢复流程（压制释放/受击恢复/
        // 失衡序列）都不得把尸体拉回战斗——死亡表现由 HandleDeathTerminalState 统一保证。
        if (IsBossDead)
        {
            HandleDeathTerminalState();
            return;
        }

        // 强韧度归位：失衡结束（Poise 倒计时自管理走完，IsImbalanced 翻 false）瞬间恢复常驻 1。
        // Poise 侧契约不再改，这里只查询边沿；必须放在失衡早退分支之前。
        if (bossPoise != null)
        {
            bool nowImbalanced = bossPoise.IsImbalanced;
            if (prevImbalanced && !nowImbalanced)
            {
                if (bossToughness != null) bossToughness.ResetToDefault();
                Debug.Log("[BossAI] 失衡结束，强韧度归位常驻 " + (bossToughness != null ? bossToughness.DefaultToughness.ToString("0.#") : "1"));
            }
            prevImbalanced = nowImbalanced;
            // 失衡窗口对齐（BUG 修复）：Poise 是失衡的唯一权威（易伤倍率/可处决次数都读它）。
            // 压制（处决/大招）期间 Poise 的倒计时照常走（口径：失衡窗口不因压制暂停），
            // 而本组件在 suppressed 分支提前 return、imbalanceTimer 被冻结 → 释放后两者会
            // 差出一整段压制时长（Poise 已结束、AI 仍卡在失衡分支）：不决策、不驱动慢步
            // （慢走原地走）、也不做收尾（停在背剑 Idle）。任何一侧结束都在这里统一收口。
            if (imbalanceTimer > 0f && !nowImbalanced
                && (airAttackCtrl == null || !airAttackCtrl.IsAirImbalanceActive))
                EndImbalanceWindow();
        }

        // AI 压制（大招演出）：最高优先级，冻结全部行为，直到玩家大招结束 ReleaseSuppression
        if (suppressed)
        {
            return;
        }

        // ★2026-10-20 用户反馈修复：空中攻击期间（含空中失衡倒地/起身）AI 决策与动画编排全部让位给
        // BossAirAttackController —— 否则老 AI 仍会在这段时间切 SlowWalk/Approach 之类的动作，
        // 观感就是"BOSS 腾空过程中偶尔走两步"。
        if (airAttackCtrl != null && airAttackCtrl.IsAirborne)
        {
            return;
        }

        // 背剑 Idle 兜底（幂等）：进战后绝不允许停在战斗前姿态——该状态没有招式出边，
        // 一停就是永久站桩（表现="回到战斗开始前的状态，未拔剑、大剑在背上"）。
        EnsureCombatStance();

        // 失衡无法行动：削韧满触发。不再冻结站桩——跑"失衡序列"轮换（BossPhase「失衡序列」优先，
        // 缺失回落 BossAI Sheet 的 imbalanceSequence）：等入场受击（不可打断的那段）播完后按序循环出招，
        // 单项播完或被命中打断（四向受击播完）都推进下一项。whirl 已按口径从表里去掉；
        // defense 会被 IsSkillForbiddenDuringImbalance 跳过（入场是 Slide_B＝滑步）。
        // 失衡期不播滑步：SetBlockerPush(false) 关推挤 + SlideBudgetReady 硬闸。
        // 倒计时与 Poise 对齐（触发即走、到时自动结束并重置失衡条）：压制期间本组件不跑 Update，
        // imbalanceTimer 会落在 Poise 后面，所以上面用 Poise 的边沿做收口，本分支只管未结束时的轮换。
        if (imbalanceTimer > 0f)
        {
            // 禁止滑步（用户口径 2026-10-18）：失衡窗口内关掉角色推挤——失衡期 BOSS 没有主动走位，
            // 玩家贴身攻击时 CharacterBlocker 会每帧把 BOSS 推开，观感就是"受击动画期间滑步"。
            SetBlockerPush(false);

            imbalanceTimer -= Time.deltaTime;
            if (imbalanceTimer <= 0f)
            {
                // 空中倒地/起身尚未收场：先不调 EndImbalanceWindow（RestoreSlowWalkAfterImbalance 会与
                // Falldown/起身动画抢状态）。正常 16s 内不会发生，纯兜底——等 NotifyAirImbalanceLanded 后再由本分支收口。
                if (airAttackCtrl != null && airAttackCtrl.IsAirImbalanceActive)
                {
                    return;
                }
                Debug.Log("[BossAI] 失衡结束，恢复行动");
                // 收尾：若停在受击/待机态（Hit→Idle 出边，而 Idle 无招式出边且发招边全挂
                // SlowWalk），正常权重决策会在 Idle 里发死参数继续站桩——送回慢步无缝接管。
                // 连段/防御等招式态不打断：自然播完回慢步后决策窗口恢复。
                EndImbalanceWindow();
            }
            else if (IsSlowWalking())
            {
                // 失衡期也要驱动慢步位移（BUG 修复：慢走原地走）：失衡序列出招前会把 BOSS
                // 送回 SlowWalk_Left（所有发招出边都挂在它上面），而 SlowWalk 的 clip 无根位移、
                // OnAnimatorMove 在决策窗口又不应用 root motion——本分支以前提前 return，
                // 结果是动画在走、人不走 = 原地走。转向交给序列（发招前对准玩家），这里只补位移。
                TurnTowardPlayer(Time.deltaTime);
                CircleAroundPlayer(Time.deltaTime);
            }
            // 序列自愈重启：协程因压制/受击恢复编排让位退出后，失衡未结束就重新拉起
            // （压制释放的恢复编排先播完受击反应，recoveryRoutine 清空后此处交给序列）；
            // 禁用期间 Update 不跑，释放后由本分支接管。
            // 入场受击锁定期间（不可打断的那一段）不拉起序列；序列里全是禁播项时也不拉起（防每帧空转）
            if (imbalanceSequenceRoutine == null && recoveryRoutine == null
                && !imbalanceEntryHurtLock
                && (airAttackCtrl == null || !airAttackCtrl.IsAirImbalanceActive)
                && animator != null
                && (bossPoise == null || bossPoise.IsImbalanced)
                && skillTable != null && HasPlayableImbalanceSequence())
            {
                imbalanceSequenceRoutine = StartCoroutine(ImbalanceSequenceRoutine());
            }
            return;
        }

        // 失衡窗口已结束：恢复角色推挤（见上）
        SetBlockerPush(true);

        // 冷却推进
        float dt = Time.deltaTime;
        cdCombo1 = Mathf.Max(0, cdCombo1 - dt);
        cdSpike = Mathf.Max(0, cdSpike - dt);

        cdJump = Mathf.Max(0, cdJump - dt);
        cdWhirl = Mathf.Max(0, cdWhirl - dt);
        cdFocus = Mathf.Max(0, cdFocus - dt);
        cdDefense = Mathf.Max(0, cdDefense - dt);

        // P1 阶段刷新：按 BossPhase 条件选阶段并套用其节奏参数（tick / 冷却倍率 / 目标距离 / 空档容忍）
        RefreshPhase();

        // 空中攻击闸门：血量低于阈值后置 pending，等下一个决策窗口释放（全场只放一次；debugAirAttack 可强制）
        if (!airAttackUsed && !airAttackPending && bossHealth != null
            && (debugAirAttack || bossHealth.GetCurrentHealth() < bossHealth.maxHealth * airAttackHpThreshold))
        {
            airAttackPending = true;
        }

        // Showcase 展示模式：绕过正常决策，依次循环展示招式
        if (debugShowcase)
        {
            UpdateShowcase();
            return;
        }
        // showcase 关闭：恢复玩家相机（若之前切换过）
        if (showcaseCamChecked)
        {
            RestorePlayerCamera();
        }

        // 惩罚计数重置
        if (playerHitStreak > 0 && Time.time - lastHitTime > punishmentResetTime)
        {
            playerHitStreak = 0;
        }

        // 始终面向玩家：非攻击连段（决策窗口：慢步/待机/进战，及快步接近中）每帧持续转向玩家，
        // 攻击连段期间锁视角（朝向交给动画/连段逻辑）。
        // ⚠ 进战前（battleStarted=false）不追玩家：场景约定要求 BOSS 开局【背对玩家】站着，
        //   由 noticePlayer(玩家进 30m) → EquipAndTurnToPlayer 的转身动画完成"发现玩家后回头"。
        //   若这里照旧每帧 TurnTowardPlayer，背对姿态会在 Play 第一帧就被抹掉。
        // 攻击期转向锁（红线：抬手即承诺）：进入带伤害帧的攻击状态后脚本不再改朝向；
        // 蓄力/前摇段（FocusR_Start/Loop）仍允许跟踪，进入释放态那一帧锁死。
        RefreshAttackYawLock();

        if (battleStarted && IsTrackingAllowed() && PlayerRef != null)
        {
            TurnTowardPlayer(dt);
        }

        // 慢步走位（P0）：径向维持目标战斗距离 + 切向绕圈。
        // 这是 BOSS 第一次真正"选择站位"——距离不再完全由玩家推着走；有走位意图时目标距离
        // 改为"该招的距离档"，即"为了放某招而站到能放它的位置"。
        // 走位意图计时：只有"没被压制/没失衡"时才走表（受击硬直期间自动暂停、不清零）
        if (pendingSkill != null && !suppressed && imbalanceTimer <= 0f) pendingTimer += dt;

        // 发招锁解除：动画真正切进攻击状态（离开决策窗口）后才允许下一次决策
        if (attackCommanded && !IsInDecisionWindow()) attackCommanded = false;

        if (IsSlowWalking() && PlayerRef != null)
        {
            CombatMove(dt);
        }

        // 间隔后攻击起手转向。攻击期转向锁开启时，这里不再"出招瞬间硬转"——
        // 那是攻击帧内转向，玩家看到抬手也无法判断方向；改为蓄力/前摇段持续跟踪（IsTrackingAllowed）。
        RefreshAttackYawLock();   // 状态可能刚切进攻击态：起手判定要用最新锁状态
        CheckAttackStartTurn();

        // 决策 tick
        tickTimer += dt;
        if (tickTimer < effTickInterval) return;
        tickTimer = 0f;

        if (!IsInDecisionWindow()) return;

        // 面向检查：未面向玩家（夹角 > faceAngleTolerance）时不发招，
        // 继续等每帧转向转到位（连段期间方向锁死，不在此列）。
        // 未面向时：慢步/待机中清 comboSelect/AttackIndex 防残留复读；
        // 快步接近中不清——ApproachStart 起手段没有攻击出边，发招参数必须存活
        // 到 ApproachLoop 落地才被消费，这里清掉会导致"跑步冻到 2.5s 兜底"。
        if (!IsFacingPlayer(out float angle))
        {
            if (!IsApproaching())
            {
                animator.SetInteger(comboSelectHash, 0);
                animator.SetInteger(attackIndexHash, 0);
            }
            if (debugFacing && angle > lastLoggedAngle + 20f)
            {
                lastLoggedAngle = angle;
                Debug.Log($"[BossAI] 转身追玩家中... 夹角 {angle:0}°");
            }
            return;
        }
        if (debugFacing && lastLoggedAngle > 0f)
        {
            Debug.Log("[BossAI] 已面向玩家，恢复决策");
            lastLoggedAngle = 0f;
        }

        // 接近完全由 Decide 驱动：dist>farDistance 时 StartApproach（跑步动画快步接近），
        // 进入攻击范围（<=farDistance）后立刻发招。不在 Update 无条件拉近（避免贴脸才攻击）。
        Decide();
    }

    // ===== Showcase 展示模式（固定机位录制用）=====
    /// <summary>
    /// 招式展示模式：BOSS 依次循环展示 showcaseSkillOrder 里的招式。
    /// 流程：进战模拟（拉玩家触发 noticePlayer）→ 决策窗口依次触发招式 →
    /// 位移类招式播完快步跑回原点 → 转身还原 → 下一个招式。
    /// </summary>
    private void UpdateShowcase()
    {
        if (PlayerRef == null) return;

        // 相机切换：showcase 启用 ShowcaseCamera + 禁用玩家相机（FreeLook 不再驱动主相机）
        EnsureShowcaseCamera();

        // 记录原点（进战前位置/朝向）
        if (!showcaseInitialized)
        {
            showcaseInitialized = true;
            showcaseOrigin = transform.position;
            showcaseOriginRotY = transform.eulerAngles.y;
            // 展示模式：恢复 BOSS 血量并复活（避免此前死亡状态干扰展示）
            var hp = GetComponentInChildren<Script.Base.BattleAttribute.Health>(true);
            if (hp != null && hp.IsDead())
            {
                hp.RestoreHealth();
                deathTerminalHandled = false;      // 展示模式复活：解除死亡终局闸门
                deathPresentationStarted = false;  // 解除死亡表现闸门（复活后可再死再演）
                Debug.Log("[BossAI][Showcase] BOSS 复活并满血");
            }
        }

        float dist = Vector3.Distance(transform.position, PlayerRef.position);

        // 进战模拟：未进战（>30m）时把玩家拉到 BOSS 面前 8m，触发 noticePlayer
        if (dist > 30f)
        {
            Vector3 toBoss = (transform.position - PlayerRef.position);
            toBoss.y = 0f;
            if (toBoss.sqrMagnitude > 0.0001f)
            {
                Vector3 playerPos = transform.position - toBoss.normalized * 8f;
                playerPos.y = PlayerRef.position.y;
                PlayerRef.position = playerPos;
            }
            return; // 等 noticePlayer 触发进战（距离 <30）
        }

        // 进战后：决策窗口（慢步/待机）触发招式
        if (showcasePhase == 0 && IsInDecisionWindow())
        {
            showcasePhase = 1;
            showcaseWaitTimer = 0.5f;
        }

        if (showcasePhase == 1 && IsInDecisionWindow())
        {
            // 等待小停顿（让上一个招式的收招/镜头稳定）
            showcaseWaitTimer -= Time.deltaTime;
            if (showcaseWaitTimer <= 0f)
            {
                // spike 子流程：第 1 段回原位后（substep==1），继续第 2 段（玩家身后再突刺）
                if (showcaseCurSkill == "spike" && showcaseSubStep == 1)
                {
                    MovePlayerBehind();
                    showcaseWaitTimer = 0.6f;
                    showcaseSubStep = 2;
                    StartSpike();
                    showcasePhase = 2;
                }
                else
                {
                    AdvanceShowcaseSkill();
                    showcasePhase = 2; // 等招式播完回慢步
                }
            }
        }
        else if (showcasePhase == 2 && IsInDecisionWindow())
        {
            // 招式播完回到慢步/待机：处理特殊招式子流程（spike 两次突刺+回身斩、defense 演示）
            if (HandleShowcaseSubStep())
            {
                // 子流程还有后续 → 继续（phase 已内部切换）
            }
            else
            {
                showcasePhase = 3; // 一律回原位
            }
        }
        else if (showcasePhase == 3)
        {
            // 跑回原点（脚本移动 + 跑步动画视觉）
            if (MoveBackToOrigin())
            {
                // 回到原点，转身还原初始朝向
                transform.rotation = Quaternion.Euler(0f, showcaseOriginRotY, 0f);
                showcaseWaitTimer = 0.5f;
                showcasePhase = 1;
            }
        }
    }

    /// <summary>
    /// 触发当前 showcase 招式（无视冷却）。所有招式播完统一回原位（phase 3）。
    /// </summary>
    private void AdvanceShowcaseSkill()
    {
        if (showcaseSkillOrder == null || showcaseSkillOrder.Length == 0) return;
        string skill = showcaseSkillOrder[showcaseIndex % showcaseSkillOrder.Length];
        showcaseIndex++;
        showcaseCurSkill = skill;
        showcaseSubStep = 0;

        switch (skill)
        {
            case "combo1": StartCombo1(); break;
            case "spike": StartSpike(); break;
            case "jump": StartJumpAttack(); break;
            case "whirl": StartWhirlwind(); break;
            case "focus": StartFocusR(); break;
            case "defense": StartShowcaseDefense(); break;
            default: StartCombo1(); break;
        }
        Debug.Log($"[BossAI][Showcase] 展示招式: {skill} (#{showcaseIndex})");
    }

    /// <summary>
    /// 启动防御展示：交给 BossDefenseController 演示（举盾→3次格挡→反击）。
    /// </summary>
    private void StartShowcaseDefense()
    {
        var defense = GetComponent<BossDefenseController>();
        if (defense != null)
        {
            // 展示模式的防御不经过 StartDefense（走 BossDefenseController 的演示），
            // 这里补一次出招登记：把伤害倍率归位到 defense 技能（否则会残留上一招 focus 的 ×2.5）。
            NoteSkillStarted("defense");
            defense.StartShowcaseDemo();
        }
        else
        {
            StartDefense();
        }
    }

    /// <summary>
    /// 处理特殊招式的子流程（招式播完回慢步时调用）。
    /// 返回 true=子流程还有后续（继续展示，phase 已切换）；false=招式完成（回原位）。
    /// spike：突刺 → 回原位 → 玩家移身后再突刺 → 回身斩 → 回原位
    /// defense：举盾 → 放下 → 再举盾 → 模拟 3 次被攻击 → 反击
    /// </summary>
    private bool HandleShowcaseSubStep()
    {
        if (showcaseCurSkill == "spike")
        {
            showcaseSubStep++;
            if (showcaseSubStep == 1)
            {
                // 第 1 段突刺播完：回原位（phase 3），回原位后 phase 1 继续第 2 段
                return false;
            }
            if (showcaseSubStep == 2)
            {
                // 第 2 段突刺播完（玩家已移身后）：回身斩应由 OnSpikeEnd 触发。
                // 等回身斩播完（回慢步）→ 回原位完成整个 spike 展示
                return false;
            }
            return false;
        }

        if (showcaseCurSkill == "defense")
        {
            // 防御演示：BossDefenseController 自动走"举盾→3次格挡→反击→背面→收盾"。
            // 演示仍在运行（boss 在防御/反击流程中）→ 保持等待，不推进；
            // 演示完成（debugTestMode 复位）→ 回原位。
            var defense = GetComponent<BossDefenseController>();
            if (defense != null && defense.IsShowcaseDemoRunning())
            {
                return true; // 仍在演示中，保持 phase 2（子流程未完成）
            }
            return false; // 演示完成 → 回原位
        }

        // 普通招式：完成回原位
        return false;
    }

    /// <summary>
    /// 把玩家瞬移到 BOSS 身后 2m（模拟突刺穿过后的站位，触发回身斩）。
    /// </summary>
    private void MovePlayerBehind()
    {
        if (PlayerRef == null) return;
        Vector3 behind = transform.position - transform.forward * 2f;
        behind.y = PlayerRef.position.y;
        PlayerRef.position = behind;
        Debug.Log("[BossAI][Showcase] 玩家移到 BOSS 身后，等待回身斩派生");
    }

    /// <summary>
    /// 跑回原点（脚本水平移动）。返回是否已到达。
    /// 播 Approach 跑步动画作视觉（OnAnimatorMove 的 Approach 分支在 showcase 下
    /// 用脚本位移替代 root motion——见 OnAnimatorMove 处理）。
    /// </summary>
    private bool MoveBackToOrigin()
    {
        Vector3 toOrigin = showcaseOrigin - transform.position;
        toOrigin.y = 0f;
        float distToOrigin = toOrigin.magnitude;

        if (distToOrigin < 0.3f)
        {
            // 已到达：恢复慢步
            animator.SetInteger(comboSelectHash, 0);
            return true;
        }

        // 播跑步动画（Approach）
        animator.SetInteger(comboSelectHash, 2);
        // 朝原点移动（速度接近 approachMaxMovePerSec）
        Vector3 moveDir = toOrigin / distToOrigin;
        Vector3 delta = moveDir * (approachMaxMovePerSec * Time.deltaTime);
        MoveViaController(delta);
        // 转向移动方向
        transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(moveDir), 8f * Time.deltaTime);
        return false;
    }

    /// <summary>
    /// Showcase 相机切换：启用 ShowcaseCamera，禁用玩家 FreeLook（主相机不再被驱动）。
    /// 用缓存引用避免每帧 Find。showcase 关闭时恢复（由 Update 里 debugShowcase=false 分支处理）。
    /// </summary>
    private void EnsureShowcaseCamera()
    {
        if (showcaseCamChecked) return;
        showcaseCamChecked = true;

        showcaseCam = GameObject.Find("ShowcaseCamera");
        playerCamGo = GameObject.Find("Player Camara");
        playerCamFreeLook = playerCamGo != null ? playerCamGo.GetComponent<Cinemachine.CinemachineFreeLook>() : null;
        proxyGo = GameObject.Find("CameraFollowProxy");

        if (showcaseCam != null)
        {
            var cam = showcaseCam.GetComponent<Camera>();
            if (cam != null) cam.enabled = true;
        }
        if (playerCamFreeLook != null) playerCamFreeLook.enabled = false;
        if (proxyGo != null) proxyGo.SetActive(false);
        // PlayerCameraReset 在 Player Camara 上，FreeLook 禁用后它也不该工作
        var reset = playerCamGo != null ? playerCamGo.GetComponent<PlayerCameraReset>() : null;
        if (reset != null) reset.enabled = false;
    }

    /// <summary>
    /// 恢复玩家相机（showcase 关闭时由 Update 调用）。
    /// </summary>
    private void RestorePlayerCamera()
    {
        if (!showcaseCamChecked) return;
        showcaseCamChecked = false;

        if (showcaseCam != null)
        {
            var cam = showcaseCam.GetComponent<Camera>();
            if (cam != null) cam.enabled = false;
        }
        if (playerCamFreeLook != null) playerCamFreeLook.enabled = true;
        if (proxyGo != null) proxyGo.SetActive(true);
        var reset = playerCamGo != null ? playerCamGo.GetComponent<PlayerCameraReset>() : null;
        if (reset != null) reset.enabled = true;
    }

    /// <summary>
    /// 攻击瞄准偏置：仅蓄力上挑（FocusEnergy_Attack01）期间每帧钉朝向——这个动画的
    /// 出剑点在身体一侧，正对玩家时剑从玩家侧边掠过（命中率低）。偏置方向由玩家
    /// 相对 BOSS 的横向偏移决定。动画旋转在 OnAnimatorMove 应用，此处 LateUpdate
    /// 最后校正，保证最终朝向为瞄准方向（动画动作不受影响）。
    /// 突刺（SpikeAttack11）不在此列：瞄准改为进入状态瞬间一次性锁定（CheckAttackStartTurn），
    /// 穿过后不再每帧拉回（根治穿后抽搐）。
    /// </summary>
    /// <summary>
    /// 是否已面向玩家（水平夹角在容差内）。
    /// </summary>
    private bool IsFacingPlayer(out float angle)
    {
        angle = 180f;
        if (PlayerRef == null) return false;
        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0;
        if (toPlayer.sqrMagnitude < 0.0001f) { angle = 0f; return true; }
        Vector3 forward = transform.forward;
        forward.y = 0;
        forward.Normalize();
        angle = Vector3.Angle(forward, toPlayer.normalized);
        return angle <= faceAngleTolerance;
    }

    /// <summary>
    /// 慢步窗口中的转身：实时朝玩家当前位置 Slerp（玩家移动则持续追踪）。
    /// </summary>
    private void TurnTowardPlayer(float dt)
    {
        if (IsAttackYawLocked) return;   // 红线：攻击已发动，朝向已承诺，不许再转
        if (PlayerRef == null) return;
        Vector3 dir = PlayerRef.position - transform.position;
        dir.y = 0;
        if (dir.sqrMagnitude < 0.0001f) return;
        Quaternion target = Quaternion.LookRotation(dir.normalized);
        transform.rotation = Quaternion.Slerp(transform.rotation, target, turnToPlayerSpeed * dt);
    }

    /// <summary>
    /// 状态切换检测：1) 蓄力/待机后出招瞬间强制面向玩家（出招前玩家走位躲闪，
    /// 出招瞬间对准保证命中）；2) 进入龙卷链起手 Pick&Slashx2 的瞬间布防链尾
    /// 触发器 doWhirlChain——触发器带锁存，此刻设置只会在 0.99 链尾边消费，
    /// 期间无其他过渡可误触，播完即进 SteelWhirlwind。
    /// </summary>
    private void CheckAttackStartTurn()
    {
        if (animator == null || PlayerRef == null) return;
        int cur = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (cur == prevStateHash) return;
        prevStateHash = cur;

        // 招式伤害倍率的「按状态生效」（2026-10-22）：名单为空时什么都不做；
        // 名单非空（如 focus 只列 FocusR_Attack02）时，进入名单内状态写招式倍率，
        // 进入名单外状态（蓄力段 / 蓄力下砸之后的派生斩）归一为 ×1。
        ApplyStateDamageMultiplier(cur);

        // 安全网：离开"带伤害帧的攻击状态"时强制关闭所有攻击盒。
        // 伤害帧是动画事件开的（OnDamageStart）、收的（OnDamageEnd）；一旦状态提前切走
        // （受击打断 / 过渡吞掉事件 / 事件时间晚于状态时长），攻击盒会残留到慢步/待机里
        // → 表现成"走路也能打到人"。回身斩的窗口被后移到 clip 3.30s 后这条尤其必要。
        if (!InHashList(DamageStateHashes, cur))
        {
            foreach (var hb in GetComponentsInChildren<Script.Base.Hitbox.HitboxController>(true))
                if (hb != null) hb.ForceDisableIfEnabled();
        }

        // 突刺穿体开关：进入 SpikeAttack11 移除全部阻挡源（可穿体触发回身斩）；
        // 离开突刺状态立即全部恢复。
        SetSpikePassThrough(cur == SpikeAttack11Hash);

        // 攻击期强力瞄准：进状态就开始精确对准，到第一个伤害帧收口锁死。
        // 与下面突刺的 StartSpikeAim 不同，本机制【不】被 attackYawLock 拦截——它要的正是
        // "抬手→伤害帧"这段允许转的窗口；伤害帧一到立即交还，之后照旧锁死（见 NotifyDamageFrameStarted）。
        //
        // 三档处理（2026-10-18 用户点名扩招）：
        //  ① 仅进场瞬瞄（Whirl_Start）：伤害帧几乎与进场同帧开启，没有前摇可逐帧瞄 ⇒ 进场瞬间对齐一次，
        //     不抑制动画旋转（否则旋风自己那一圈会被拧掉）；② 常规强瞄：进状态→首伤害帧逐帧跟踪；
        //     ③ 多段窗口（Pick&Slashx2）：每次 OnDamageEnd 后再瞄，直到下一段 OnDamageStart（见 NotifyDamageWindowEnded）。
        if (IsAttackStrongAimSnapOnlyState(cur))
        {
            StopAttackStrongAim();
            SnapYawToPlayer(strongAimSnapAngle);
            if (debugFacing) Debug.Log("[BossAI] 攻击期瞬瞄（仅进场）state=" + StrongAimStateName(cur));
        }
        else if (IsAttackStrongAimState(cur))
        {
            StartAttackStrongAim(cur);
        }
        else if (strongAimRoutine != null)
        {
            StopAttackStrongAim();   // 切到名单外的状态：立刻收口（协程自身也会检测，这里抢一帧）
        }

        // 进入突刺瞬间：锁定冲刺方向 + 启动强力瞄准（平滑）。
        // 冲刺方向锁一次后不再跟随玩家——穿过玩家后不反转（根治穿后抽搐）。
        // 强力瞄准 = 精确对准玩家（无偏置，直线突进保证命中）+ 0.6s 平滑过渡（不突兀），
        // 期间抑制动画 RootQ 旋转（强瞄的 Slerp 独占转向，时长严格生效）。
        // 夹角 > strongAimAngle（默认45°）时不强瞄（避免大角度突兀转头），
        // 用当前朝向直接冲刺（方向已在进入瞬间锁定）。
        if (cur == SpikeAttack11Hash)
        {
            Vector3 fwd = transform.forward; fwd.y = 0f; fwd.Normalize();
            if (fwd.sqrMagnitude > 0.0001f)
            {
                spikeLungeDir = fwd.normalized;
            }
            // 攻击期转向锁：不再启动"攻击态内 0.6s 强瞄"——冲刺方向由上一行的 transform.forward 承诺，
            // 玩家看到抬手即可判断冲刺方向并躲开。（旧行为还会在夹角 >45° 时直接放弃瞄准、笔直冲空气）
            if (!attackYawLock) StartSpikeAim();
        }

        // 蓄力释放（FocusR_Attack02/08）：旧实现在"进入释放态那一帧硬转对准玩家"——
        // 这正是攻击帧内转向，玩家看到抬手也无法判断方向。转向锁开启时取消，
        // 改由蓄力段（FocusR_Start/FocusR_Loop）持续跟踪把朝向转到位（见 IsTrackingAllowed）。
        if ((cur == FocusRAttack02Hash || cur == FocusRAttack08Hash) && !attackYawLock)
        {
            Vector3 dir = PlayerRef.position - transform.position;
            dir.y = 0;
            if (dir.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(dir.normalized);
            }
        }
        else if (cur == PickAndSlashHash)
        {
            animator.ResetTrigger(doWhirlChainHash);
            animator.SetTrigger(doWhirlChainHash);
        }
        else if (cur == SlowWalkLeftHash || cur == SlowWalkRightHash)
        {
            battleStarted = true; // 进战（开局拔刀转身链的落点）：背剑 Idle 兜底自此生效
            // 落地慢步（任一连段/接近收尾回到慢步）：清整数参数残留 + 重置预锁存触发器。
            // 特别是接近 2.5s 兜底落地时残留的 comboSelect=2，会经即时出边瞬间
            // 重进 ApproachStart 形成"跑步→跑步"循环；触发器若在非决策上下文
            // （过渡中/连段中）被设下而未消费，落地时会自发招——一并重置。
            // 决策窗口内发招的触发器同帧即被消费，此处重置不会误杀合法意图。
            animator.SetInteger(comboSelectHash, 0);
            animator.SetInteger(attackIndexHash, 0);
            animator.ResetTrigger(doSpikeHash);
            animator.ResetTrigger(doDefenseHash);
            animator.ResetTrigger(doWhirlwindHash);
            animator.ResetTrigger(doWhirlChainHash);
        }
    }

    /// <summary>
    /// 同步突刺冲刺方向：AimAtPlayer 强瞄硬转朝向后调用，
    /// 让 OnAnimatorMove 的位移也沿新朝向（否则朝向与位移不一致）。
    /// </summary>
    public void SyncSpikeLungeDir()
    {
        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        if (fwd.sqrMagnitude > 0.0001f)
        {
            spikeLungeDir = fwd.normalized;
        }
    }

    /// <summary>
    /// 突刺起步强力瞄准（平滑版）：进入 SpikeAttack11 瞬间调用。
    /// 与玩家夹角 ≤ strongAimAngle 时，在 spikeAimDuration（默认0.6s）内平滑精确对准
    /// 玩家（无偏置）——强力瞄准与平滑转向共存：强瞄保证直线突进命中，
    /// 平滑保证不突兀。期间抑制动画 RootQ（Slerp 独占转向）。
    /// 冲刺方向逐帧跟随平滑转向（位移与转向一致），协程结束即锁死不再变
    /// （穿过后不追玩家，根治抽搐）。
    /// 夹角过大时不强瞄（避免大角度突兀转头），用进入瞬间锁定的朝向直接冲刺。
    /// </summary>
    public void StartSpikeAim()
    {
        if (attackYawLock) return;   // 攻击期转向锁：攻击态内不再瞄准（瞄准已在前摇/决策窗口完成）
        if (PlayerRef == null) return;
        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0f;
        if (toPlayer.sqrMagnitude < 0.0001f) return;

        Vector3 fwd = transform.forward; fwd.y = 0f; fwd.Normalize();
        float angleToPlayer = Vector3.Angle(fwd, toPlayer.normalized);
        if (angleToPlayer > strongAimAngle) return;

        if (spikeAimCoroutine != null) StopCoroutine(spikeAimCoroutine);
        spikeAimCoroutine = StartCoroutine(SpikeAimRoutine(toPlayer.normalized));
    }

    private IEnumerator SpikeAimRoutine(Vector3 targetDir)
    {
        int suppressTok = AcquireAnimRotationSuppress();
        Quaternion start = transform.rotation;
        Quaternion target = Quaternion.LookRotation(targetDir);
        float t = 0f;
        while (t < spikeAimDuration)
        {
            // 大招压制打断：立刻交还转向锁，别让 suppressAnimRotation 卡在 true（否则释放后 BOSS 不再自转）
            if (suppressed)
            {
                ReleaseAnimRotationSuppress(suppressTok);
                spikeAimCoroutine = null;
                yield break;
            }
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / spikeAimDuration);
            // 平滑缓动（先快后慢）
            transform.rotation = Quaternion.Slerp(start, target, 1f - (1f - k) * (1f - k));
            // 逐帧同步冲刺方向：转向过程中位移连续平滑变化，与转头一致
            Vector3 f = transform.forward; f.y = 0f;
            if (f.sqrMagnitude > 0.0001f) spikeLungeDir = f.normalized;
            yield return null;
        }
        transform.rotation = target;
        Vector3 f2 = transform.forward; f2.y = 0f;
        if (f2.sqrMagnitude > 0.0001f) spikeLungeDir = f2.normalized;
        ReleaseAnimRotationSuppress(suppressTok);
        spikeAimCoroutine = null;
    }

    // ===================== 攻击期强力瞄准（蓄力攻击的后续招） =====================
    // 背景：2026-10-15 上了「攻击期转向锁」（attackYawLock），进攻击状态后脚本一律不改朝向——
    // 于是动画事件 AimAtPlayer 在攻击状态内全部被拦成死代码（本文件 + GreatSwordComboEvents 都有拦截）。
    // 后果：蓄力下砸链（FocusR_Attack02 → FocusR_Attack08）两段都【既没有瞄准事件、也拿不到任何脚本瞄准】，
    // 朝向完全由"进状态时的角度 + 动画自带 root 旋转"决定；实测 2026-10-18 日志里
    // FocusR_Attack08 出现过 82°/106° 的伤害帧朝向误差（横向脱靶 ~1m，必空）。
    // 本机制补的是锁的"前半段"：进入配置的攻击状态 → 逐帧精确对准玩家（角速度受限 + 抑制动画 root 旋转）
    // → 第一个伤害帧（OnDamageStart）一到就收口并交还旋转抑制，之后照旧锁死（抬手到落刀之间仍可被躲）。

    /// <summary>把 Inspector 的 3 个状态名列表编译成 hash 表（Awake 调一次）。</summary>
    private void BuildStrongAimStateHashes()
    {
        strongAimStateHashes = BuildHashList(strongAimAttackStates);
        strongAimMultiWindowHashes = BuildHashList(strongAimMultiWindowStates);
        strongAimSnapOnlyHashes = BuildHashList(strongAimSnapOnlyStates);
    }

    private static int[] BuildHashList(string[] names)
    {
        if (names == null || names.Length == 0) return System.Array.Empty<int>();
        var list = new System.Collections.Generic.List<int>();
        foreach (var raw in names)
        {
            if (string.IsNullOrEmpty(raw)) continue;
            int h = Animator.StringToHash(raw.Trim());
            if (h != 0 && !list.Contains(h)) list.Add(h);
        }
        return list.ToArray();
    }

    /// <summary>当前状态是否在「攻击期强力瞄准」名单里。</summary>
    private bool IsAttackStrongAimState(int cur) => InHashList(strongAimStateHashes, cur);

    /// <summary>当前状态是否在「多段伤害窗口之间再瞄」名单里。</summary>
    private bool IsAttackStrongAimMultiWindowState(int cur) => InHashList(strongAimMultiWindowHashes, cur);

    /// <summary>当前状态是否在「仅进场瞬瞄」名单里。</summary>
    private bool IsAttackStrongAimSnapOnlyState(int cur) => InHashList(strongAimSnapOnlyHashes, cur);

    /// <summary>状态 hash → 名单里的原始名字（只给调试日志用）。</summary>
    private string StrongAimStateName(int hash)
    {
        if (strongAimAttackStates != null)
        {
            for (int i = 0; i < strongAimAttackStates.Length; i++)
            {
                string n = strongAimAttackStates[i];
                if (!string.IsNullOrEmpty(n) && Animator.StringToHash(n.Trim()) == hash) return n;
            }
        }
        return hash.ToString();
    }

    /// <summary>
    /// 攻击期强力瞄准入口：CheckAttackStartTurn 检测到进入名单内攻击状态时调用。
    /// 与动画事件 AimAtPlayer 的区别：不走 attackYawLock 拦截（它绕开的正是那把锁），
    /// 但只作用于"第一个伤害帧之前"，伤害帧一到立刻收口（见 NotifyDamageFrameStarted）。
    /// </summary>
    private void StartAttackStrongAim(int stateHash)
    {
        if (suppressed || IsBossDead) return;   // 压制/死亡不转向
        if (PlayerRef == null) return;

        StopAttackStrongAim();   // 重入安全：先清旧协程/令牌
        strongAimStateHash = stateHash;
        // 抑制动画 root 旋转：否则动画自带 RootQ 与脚本转向叠加，伤害帧朝向不可控
        strongAimSuppressToken = AcquireAnimRotationSuppress();
        strongAimRoutine = StartCoroutine(AttackStrongAimRoutine(stateHash));
        if (debugFacing)
            Debug.Log("[BossAI] 攻击期强力瞄准开始 state=" + StrongAimStateName(stateHash));
    }

    /// <summary>停止攻击期强力瞄准并交还旋转抑制（幂等，可从任意位置调用）。</summary>
    private void StopAttackStrongAim()
    {
        if (strongAimRoutine != null)
        {
            StopCoroutine(strongAimRoutine);
            strongAimRoutine = null;
        }
        strongAimStateHash = 0;
        if (strongAimSuppressToken != 0)
        {
            ReleaseAnimRotationSuppress(strongAimSuppressToken);
            strongAimSuppressToken = 0;
        }
    }

    /// <summary>
    /// 伤害帧到达：GreatSwordComboEvents.OnDamageStart 调用。
    /// 收口前把残余夹角（≤ strongAimSnapAngle）一次对齐——保证"伤害帧朝向一定对着玩家"，
    /// 之后交还旋转抑制、照旧由攻击期转向锁锁死，伤害窗内不再有脚本转向。
    /// </summary>
    public void NotifyDamageFrameStarted()
    {
        if (strongAimRoutine == null) return;
        if (strongAimStateHash != 0 && CurrentStateHash() != strongAimStateHash)
            return;   // 过渡中上一个 clip 的残留事件，不算本招的伤害帧
        SnapYawToPlayer(strongAimSnapAngle);
        StopAttackStrongAim();
        if (debugFacing)
            Debug.Log("[BossAI] 攻击期强力瞄准收口（伤害帧已开启，朝向锁死）");
    }

    /// <summary>
    /// 伤害窗口结束：GreatSwordComboEvents.OnDamageEnd 调用。
    /// 只对「多段伤害窗口之间再瞄」名单内的状态生效——重新开始强力瞄准，直到下一段 OnDamageStart 收口。
    /// 单段招不重开（否则会在后摇里一直压着动画旋转跟人，观感怪）。
    /// </summary>
    public void NotifyDamageWindowEnded()
    {
        if (strongAimRoutine != null) return;   // 已在瞄（正常不会发生：伤害窗内是收口状态）
        int cur = CurrentStateHash();
        if (!IsAttackStrongAimMultiWindowState(cur)) return;
        if (suppressed || IsBossDead || PlayerRef == null) return;
        StartAttackStrongAim(cur);
        if (debugFacing) Debug.Log("[BossAI] 伤害窗口结束 → 重新强瞄 state=" + StrongAimStateName(cur));
    }

    /// <summary>朝玩家做一次 yaw 对齐：仅当残余夹角 ≤ maxAngle 时才动（避免突兀硬转）。</summary>
    private void SnapYawToPlayer(float maxAngle)
    {
        if (PlayerRef == null) return;
        Vector3 dir = PlayerRef.position - transform.position;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.0001f) return;
        float curYaw = transform.eulerAngles.y;
        float targetYaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
        float deltaYaw = Mathf.DeltaAngle(curYaw, targetYaw);
        if (Mathf.Abs(deltaYaw) > maxAngle) return;   // 残余过大：追踪没跟上，不硬掰
        transform.rotation = Quaternion.Euler(0f, targetYaw, 0f);
    }

    /// <summary>
    /// 攻击期强力瞄准协程：逐帧朝玩家当前位置转（角速度受限），一直保持到伤害帧/状态切走/超时。
    /// 注意：即使已对准也继续跑（继续压着动画 root 旋转）——否则动画会在剩余前摇里把朝向带偏。
    /// 收口路径两条：外部 StopAttackStrongAim()，或本协程自然结束（只交还令牌，不 StopCoroutine 自己）。
    /// </summary>
    private IEnumerator AttackStrongAimRoutine(int stateHash)
    {
        float t = 0f;
        while (true)
        {
            if (animator == null) break;
            if (CurrentStateHash() != stateHash) break;               // 状态切走（受击/打断/连段下一段）
            if (suppressed || IsBossDead) break;                      // 大招压制 / 死亡
            if (bossPoise != null && bossPoise.IsImbalanced) break;    // 失衡
            if (t >= strongAimAttackMaxDuration) break;               // 兜底超时（伤害帧事件丢失）

            if (PlayerRef != null)
            {
                Vector3 dir = PlayerRef.position - transform.position;
                dir.y = 0f;
                if (dir.sqrMagnitude > 0.0001f)
                {
                    float curYaw = transform.eulerAngles.y;
                    float targetYaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                    float deltaYaw = Mathf.DeltaAngle(curYaw, targetYaw);
                    if (Mathf.Abs(deltaYaw) > 1.5f)
                    {
                        // 只绕 Y 轴转：Quaternion.RotateTowards 在 180° 附近轴向不确定，会带出俯仰/侧倾
                        float step = strongAimTurnSpeed > 0f ? strongAimTurnSpeed * Time.deltaTime : Mathf.Abs(deltaYaw);
                        step = Mathf.Min(step, Mathf.Abs(deltaYaw));
                        float sign = deltaYaw >= 0f ? 1f : -1f;
                        transform.rotation = Quaternion.Euler(0f, curYaw + sign * step, 0f);
                    }
                }
            }
            t += Time.deltaTime;
            yield return null;
        }
        // 自然收口（自身路径）：只交还令牌，不能 StopCoroutine 自己
        strongAimRoutine = null;
        strongAimStateHash = 0;
        if (strongAimSuppressToken != 0)
        {
            ReleaseAnimRotationSuppress(strongAimSuppressToken);
            strongAimSuppressToken = 0;
        }
    }

    /// <summary>
    /// 慢步环绕移动：绕玩家切向随机左右移动（不直线冲向玩家）。
    /// 每 circleSwitchInterval 秒随机换边；速度=strafeSpeed（环绕=慢走）。
    /// </summary>
    private void CircleAroundPlayer(float dt)
    {
        if (PlayerRef == null) return;

        // 随机换边：用固定间隔，到点随机翻转方向
        circleSwitchTimer -= dt;
        if (circleSwitchTimer <= 0f)
        {
            circleSwitchTimer = 1.5f;
            circleDir = Random.value < 0.5f ? 1 : -1;
        }

        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0f;
        if (toPlayer.sqrMagnitude < 0.0001f) return;

        // 切向方向 = 垂直玩家方向（左或右）
        Vector3 tangent = Vector3.Cross(Vector3.up, toPlayer.normalized) * circleDir;
        Vector3 move = tangent * strafeSpeed * dt;

        var cc = GetComponent<CharacterController>();
        if (cc != null && cc.enabled) cc.Move(move);
        else transform.position += move;
    }

    /// <summary>
    /// 数值实测日志：每 balanceTelemetryInterval 秒输出一行，用于把"实机节奏"与"纸面模型"对齐。
    /// 读法（调参用，不算游戏逻辑）：
    ///   两次采样之间的 BOSS 血量差 ÷ 间隔 = 该段实际 DPS（含所有来源）；
    ///   战意差值 ÷ 间隔 = 该段实际战意增速（判断 200% 到底能不能靠普攻到）；
    ///   本段受击事件数 = 该段 BOSS 实际吃到的命中次数（含连段/突刺/大招/处决）。
    /// </summary>
    private void PollBalanceTelemetry()
    {
        if (!logBalanceTelemetry || bossHealth == null) return;
        balanceTelemetryT += Time.deltaTime;
        if (balanceTelemetryT < balanceTelemetryNext) return;
        balanceTelemetryNext += Mathf.Max(1f, balanceTelemetryInterval);

        float hpRatio = (float)bossHealth.GetCurrentHealth() / Mathf.Max(1, bossHealth.maxHealth);
        float playerHpRatio = 1f;
        string willText = "?";
        if (PlayerRef != null)
        {
            var playerHealth = PlayerRef.GetComponentInChildren<Health>();
            if (playerHealth != null)
                playerHpRatio = (float)playerHealth.GetCurrentHealth() / Mathf.Max(1, playerHealth.maxHealth);

            var will = PlayerRef.GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>();
            if (will != null)
                willText = will.GetCurrentWill().ToString("0") + "/" + will.GetMaxWill().ToString("0");
        }

        Debug.Log("[Balance] t=" + balanceTelemetryT.ToString("0") + "s  BOSS=" + bossHealth.GetCurrentHealth() + "/" + bossHealth.maxHealth
            + "（" + (hpRatio * 100f).ToString("0") + "%）  玩家=" + (playerHpRatio * 100f).ToString("0") + "%"
            + "  战意=" + willText
            + "  处决机会=" + (bossPoise != null ? bossPoise.ExecutableCount.ToString() : "?")
            + (bossPoise != null && bossPoise.IsImbalanced ? "（失衡中）" : "")
            + "  本段受击事件=" + balanceDamageEvents, this);
        balanceDamageEvents = 0;
    }

    /// <summary>
    /// 被命中（OnHealthChanged 掉血）：累计惩罚计数。
    /// </summary>
    private void OnBossDamaged(int delta)
    {
        if (delta >= 0) return;
        playerHitStreak++;
        lastHitTime = Time.time;
        balanceDamageEvents++;
    }

    /// <summary>
    /// 是否处于快步接近状态（Approach 起手/循环）。
    /// </summary>
    private bool IsApproaching()
    {
        if (animator == null) return false;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        return h == ApproachStartHash || h == ApproachLoopHash;
    }

    /// <summary>
    /// 决策窗口：BOSS 处于慢步/进战待机（Idle/EquipAndTurnToPlayer）或快步接近中时做决策。
    /// 快步接近也算窗口：AI 在接近过程中持续判断距离，一旦进入攻击范围立刻发招，
    /// 避免"贴到玩家身上才开始攻击"。
    /// 攻击/防御/突刺等子状态机内不决策（连段期间方向锁死）。
    /// </summary>
    private bool IsInDecisionWindow()
    {
        if (animator == null || PlayerRef == null) return false;
        var st = animator.GetCurrentAnimatorStateInfo(0);
        if (st.shortNameHash == SlowWalkLeftHash || st.shortNameHash == SlowWalkRightHash) return true;
        // 快步接近中也可决策：距离够近立刻发招（打断 Approach）
        if (IsApproaching()) return true;
        // 进战前/待机：Base 层 Idle、EquipAndTurnToPlayer（战斗前也允许面向玩家）
        return st.shortNameHash == IdleHash || st.shortNameHash == EquipAndTurnHash;
    }

    /// <summary>
    /// 是否处于真正的慢步状态（SlowWalk_Left/Right）。
    /// 环绕移动等"战斗中行为"只应在慢步时执行——进战前待机(Idle/Equip)不环绕。
    /// </summary>
    private bool IsSlowWalking()
    {
        if (animator == null) return false;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        return h == SlowWalkLeftHash || h == SlowWalkRightHash;
    }

    /// <summary>
    /// 核心决策：惩罚优先 → 距离档位选连段（冷却过滤）。
    /// </summary>
    private void Decide()
    {
        // 快步接近中不清参：ApproachStart 起手段没有攻击出边，本 tick（或更早）
        // 设下的发招参数必须存活到 ApproachLoop 落地才被消费，清掉就是跑步冻结的根源。
        // 慢步/待机中照常清理：这些状态出边即时消费参数，残留才会引发复读漂移。
        if (!IsApproaching())
        {
            animator.SetInteger(comboSelectHash, 0);
            animator.SetInteger(attackIndexHash, 0);
        }

        float dist = Vector3.Distance(transform.position, PlayerRef.position);

        // 决策日志快照复位（由 TryWeightedAttack / 各分支填充，WriteDecisionLog 输出）
        ResetDecisionSnapshot();

        // ===== 发招锁（真 BUG 修复）=====
        // 上一 tick 已发过招，但动画过渡要 1~2 帧才切进攻击状态；这期间 IsInDecisionWindow 仍为 true。
        // 若不锁，会在 0.2s 内连发第二招 → 第二招被过渡吞掉（冷却却照扣）。实测：蓄力唯一一次机会就这样丢了。
        if (attackCommanded)
        {
            logPool = "locked";
            WriteDecisionLog("fireLocked", dist);
            return;
        }

        // ===== 空中攻击（确定性闸门：血量线下必放、全场一次；不参与随机权重池）=====
        // 放在调试分支之前：debugAirAttack 可与其它调试开关共存，便于单独录招。
        if (airAttackPending)
        {
            airAttackPending = false;
            if (!airAttackUsed)
            {
                FireSkill("airAttack", dist);
                WriteDecisionLog("airAttack", dist);
                return;
            }
        }

        // DEBUG 钢铁旋风：只发 Pick&Slashx2 + 钢铁旋风（龙卷链），用于旋风冻结排查
        if (debugSteelWind)
        {
            if (cdWhirl <= 0f)
            {
                StartWhirlwind();
                logChosen = "whirl";
                logAttacked = true;
            }
            WriteDecisionLog("debugWhirl", dist);
            return; // debug 模式不走正常决策
        }

        // DEBUG 模式：按勾选顺序轮流释放勾选的招式（蓄力R），开局先突刺一次
        if (debugFocusR)
        {
            DebugProbe("Decide debug 进入, state=" + debugState + " spikeFirst=" + debugSpikeFirst + " dist=" + dist.ToString("0.0"));
            if (debugSpikeFirst && debugState == 0)
            {
                // 开局首刺：进入常规突刺距离（<=farDistance）即可放突刺，
                // 不需要贴到 midDistance——与正常决策的突刺距离一致
                if (dist > farDistance)
                {
                    DebugProbe("首刺前先靠近, dist=" + dist.ToString("0.0"));
                    StartApproach();
                    return;
                }
                debugState = 1;
                DebugProbe("开局首刺 StartSpike, dist=" + dist.ToString("0.0"));
                StartSpike();
                return;
            }
            // 循环释放蓄力R
            if (debugState == 1 || debugState == 3)
            {
                debugState = 2;
            }
            if (debugState == 2)
            {
                debugState = 2;
                StartFocusR();
                return;
            }
            debugState = 2;
        }

        // 惩罚系统：被连击 → 强制防御
        if (playerHitStreak >= punishedHits && cdDefense <= 0f)
        {
            playerHitStreak = 0;
            FireSkill("defense", dist);
            WriteDecisionLog("punish", dist);
            return;
        }

        // 距离超远 → 快步接近（追人优先于走位意图；但【不】清意图——追近了继续按原计划走位，
        // 只要没超时。实测"追赶顺手清意图"是意图丢失的第二大来源）
        if (dist > farDistance)
        {
            StartApproach();
            WriteDecisionLog("approach", dist);
            return;
        }

        // ===== P0 意图走位：上一次已锁定某招但距离不够，这一 tick 继续判断 =====
        if (pendingSkill != null)
        {
            float pendingLimit = pendingTimeout;
            if (guaranteedOnceQueue.Contains(pendingSkill) && !guaranteedOnceUsed.Contains(pendingSkill))
                pendingLimit = Mathf.Max(pendingLimit, 6f); // 兜底招：给后撤/接近留足时间
            if (!skillTable.skills.TryGetValue(pendingSkill, out var pendDef))
            {
                pendingSkill = null;
            }
            else if (BossSkillTable.DistanceMatches(pendDef, dist) && CooldownReady(pendingSkill))
            {
                string id = pendingSkill;
                pendingSkill = null;
                pendingTimer = 0f;
                FireSkill(id, dist);
                WriteDecisionLog("intentFire:" + id, dist);
                return;
            }
            else if (pendingTimer > pendingLimit)
            {
                if (debugDecision) Debug.Log("[BossAI] 意图走位超时放弃：" + pendingSkill);
                pendingSkill = null;
                pendingTimer = 0f;
                HandleIdleTimer(false);
                WriteDecisionLog("intentTimeout", dist);
                return;
            }
            else
            {
                // 走位中：不出招、不计空档（位移由 Update 的 CombatMove 每帧驱动）
                logPool = "walk";
                logPending = IsDodging() ? (pendingSkill + "|slide") : pendingSkill;
                WriteDecisionLog("walkTo:" + pendingSkill, dist);
                return;
            }
        }

        // 开局必突刺（只一次）
        if (firstAttackPending && cdSpike <= 0f)
        {
            firstAttackPending = false;
            FireSkill("spike", dist);
            WriteDecisionLog("openingSpike", dist);
            return;
        }

        // ===== 本场兜底：钢铁旋风 / 跳劈 / 突刺 各至少一次 =====
        if (TryFireGuaranteedOnce(dist)) return;

        // ===== P1 全局权重池出招 =====
        TryWeightedAttack(dist);
    }

    /// <summary>
    /// 本场兜底招式：whirl → jump → spike 依次各强制一次。
    /// 距离满足直接放；不满足则锁定 pendingSkill 走位（突刺太近时 CombatMove 会先后撤），
    /// 走位超时放宽到 6s，避免玩家贴脸时永远进不了突刺档位。
    /// </summary>
    private bool TryFireGuaranteedOnce(float dist)
    {
        if (skillTable == null || guaranteedOnceQueue.Count == 0) return false;

        for (int i = 0; i < guaranteedOnceQueue.Count; i++)
        {
            string id = guaranteedOnceQueue[i];
            if (guaranteedOnceUsed.Contains(id)) continue;
            if (!skillTable.skills.TryGetValue(id, out var def))
            {
                guaranteedOnceUsed.Add(id); // 表里没有这招，别卡住队列
                continue;
            }
            if (!CooldownReady(id)) continue;

            if (BossSkillTable.DistanceMatches(def, dist))
            {
                guaranteedOnceUsed.Add(id);
                FireSkill(id, dist);
                WriteDecisionLog("guaranteed:" + id, dist);
                return true;
            }

            // 距离不在档位：锁定意图，交给 CombatMove 调整距离（太近后撤/太远接近）
            pendingSkill = id;
            pendingTimer = 0f;
            logPending = id;
            WriteDecisionLog("guaranteedWalk:" + id, dist);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 全局权重池出招（P1）——取代原来的「序列槽位 + 减冷却」：
    ///   候选 = 全部招式 ∩ 冷却就绪 ∩ 有效权重&gt;0
    ///   权重 = 基础权重 × ∏(BossWeightMod 条件倍率/增量) × ∏(BossPhaseWeight 阶段倍率) × 反复读惩罚
    /// 抽中后：距离满足 → 立刻出招；距离不满足 → 记为 pendingSkill，走位到该招档位再出（P0 意图走位）。
    /// 槽位骨架已删除 ⇒「某招够不到就永远卡住、slot4 永远到不了」的结构性死锁不复存在。
    /// </summary>
    private void TryWeightedAttack(float dist)
    {
        var ctx = BuildEvalContext(dist);
        var pool = new System.Collections.Generic.List<BossSkillTable.SkillDef>();
        var weights = new System.Collections.Generic.List<float>();
        float total = 0f;
        var detail = new System.Text.StringBuilder();

        foreach (var kv in skillTable.skills)
        {
            var def = kv.Value;
            if (def.weight <= 0) continue;
            if (!CooldownReady(def.id)) { AppendPoolDetail(detail, def.id, -1f, "cd"); continue; }
            float w = EffectiveWeight(def, ctx);
            if (w <= 0f) { AppendPoolDetail(detail, def.id, 0f, "w0"); continue; }
            pool.Add(def); weights.Add(w); total += w;
            AppendPoolDetail(detail, def.id, w, BossSkillTable.DistanceMatches(def, dist) ? "OK" : "WALK");
        }

        logCandidates = detail.ToString();
        logTotalWeight = total.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        logPool = pool.Count.ToString();

        if (pool.Count == 0)
        {
            logEmptySlot = true;
            HandleIdleTimer(false);
            WriteDecisionLog("poolEmpty", dist);
            return;
        }

        float roll = Random.Range(0f, total);
        int pickIdx = pool.Count - 1;
        for (int i = 0; i < pool.Count; i++)
        {
            roll -= weights[i];
            if (roll < 0f) { pickIdx = i; break; }
        }
        var chosen = pool[pickIdx];

        // 距离满足 → 直接出；只差一点点（≤ pendingFireTolerance）也直接出，不走位。
        // 没有这半条，0.3m 的差距会换来 2 秒站桩（死区挡住移动 → 意图超时 → 重新抽）。
        float gap = 0f;
        if (dist < chosen.minDist) gap = chosen.minDist - dist;
        else if (dist > chosen.maxDist) gap = dist - chosen.maxDist;
        if (gap <= Mathf.Max(pendingFireTolerance, 0f))
        {
            FireSkill(chosen.id, dist);
            WriteDecisionLog(gap > 0f ? "poolPick:loose" : "poolPick", dist);
            return;
        }

        // 距离差太多 → 锁定意图并走位（P0）：站到该招的档位里去，到了再出
        pendingSkill = chosen.id;
        pendingTimer = 0f;
        logPending = chosen.id;
        WriteDecisionLog("intentSet:" + chosen.id, dist);
    }

    private void AppendPoolDetail(System.Text.StringBuilder sb, string id, float w, string tag)
    {
        if (sb.Length > 0) sb.Append('|');
        // 列内不能出现逗号（会冲掉 CSV 列），分隔符统一用 '/'
        sb.Append(id).Append("(w").Append(w.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
          .Append("/cd").Append(Num(CdOf(id)))
          .Append('/').Append(tag).Append(')');
    }

    /// <summary>出招统一入口：起手 + 冷却（× 阶段倍率）+ 反复读窗口记账。</summary>
    private void FireSkill(string id, float dist)
    {
        BattleLog.Mark("BOSS_SKILL", id + " d=" + dist.ToString("0.0"));   // 探针：BOSS 每次出招（所有招式统一入口）
        float scale = effCooldownScale > 0f ? effCooldownScale : 1f;
        switch (id)
        {
            case "combo1": StartCombo1(); cdCombo1 = combo1Cooldown * scale; break;
            case "spike": StartSpike(); cdSpike = spikeCooldown * scale; break;
            case "jump": StartJumpAttack(); cdJump = jumpAttackCooldown * scale; break;
            case "whirl": StartWhirlwind(); cdWhirl = whirlwindCooldown * scale; break;
            case "focus": StartFocusR(); cdFocus = focusEnergyCooldown * scale; break;
            case "defense": StartDefense(); cdDefense = defenseCooldown * scale; break;
            // 空中攻击：启动失败必须提前 return——FireSkill 在 switch 之后会置 attackCommanded=true，
            // 若 Begin 失败却置了发招锁，因为动画没切出决策窗口，这把锁永远不会被
            // Update 的 !IsInDecisionWindow() 解开 ⇒ AI 永久卡死。
            case "airAttack":
                if (!StartAirAttack()) return;
                break;
            default: return;
        }
        logChosen = id;
        logAttacked = true;
        idleTimer = 0f;
        attackCommanded = true;   // 置发招锁：等动画切进攻击状态再解锁（见 Decide 顶部）
        if (guaranteedOnceQueue.Contains(id)) guaranteedOnceUsed.Add(id);
        lastUsedTime[id] = Time.time;   // 防饥荒：记录本招最近一次使用
        recentSkills.Insert(0, id);
        if (recentSkills.Count > 8) recentSkills.RemoveAt(recentSkills.Count - 1);
    }

    /// <summary>冷却（纯防复读硬门）是否放行。</summary>
    private bool CooldownReady(string id)
    {
        switch (id)
        {
            case "combo1": return cdCombo1 <= 0f;
            case "spike": return cdSpike <= 0f;
            case "jump": return cdJump <= 0f;
            case "whirl": return cdWhirl <= 0f;
            case "focus": return cdFocus <= 0f;
            case "defense": return cdDefense <= 0f;
            case "airAttack": return true;   // 一次性闸门由 airAttackUsed 负责，不看冷却
            default: return false;
        }
    }

    /// <summary>
    /// 有效权重 = 基础权重 × 条件修正（BossWeightMod）× 阶段修正（BossPhaseWeight）× 反复读惩罚。
    /// 距离不参与权重：够不到的招不是"没权重"，而是"先去走位"（见 TryWeightedAttack）。
    /// </summary>
    private float EffectiveWeight(BossSkillTable.SkillDef def, BossSkillTable.EvalContext ctx)
    {
        float w = def.weight;

        for (int i = 0; i < skillTable.weightMods.Count; i++)
        {
            var m = skillTable.weightMods[i];
            if (m.skillId != def.id) continue;
            if (!skillTable.EvalCondition(m.conditionId, m.threshold, ctx)) continue;
            w = w * m.mul + m.add;
        }

        if (currentPhase != null)
        {
            for (int i = 0; i < skillTable.phaseWeights.Count; i++)
            {
                var pw = skillTable.phaseWeights[i];
                if (pw.phaseId == currentPhase.id && pw.skillId == def.id) w *= pw.mul;
            }
        }

        // 防饥荒（starvation）：久未使用的招权重随时间线性上升，防"某招整局一次都不出"。
        // 与 recencyPenalty 互补——一个压"刚用过的"（次数尺度），一个抬"很久没用的"（时间尺度）。
        // 注意：它只能救"进得了池但抽不到"的招；若某招因冷却/距离根本进不了池，补偿无用。
        if (staleWeightBonus > 0f && staleWeightRamp > 0f
            && lastUsedTime.TryGetValue(def.id, out float lu))
        {
            w *= 1f + staleWeightBonus * Mathf.Clamp01((Time.time - lu) / staleWeightRamp);
        }

        // 越界降权：当前距离不在该招档位内 → 权重打折（让它别把决策窗口全占去走位）
        // 注意：不是排除。越界招仍然可能被抽中，抽中后会走位/大位移过去（"为放某招而站位"）。
        if (!BossSkillTable.DistanceMatches(def, ctx.playerDist) && outOfBandWeightScale > 0f)
            w *= outOfBandWeightScale;

        // combo1 连续上限（保留原有防复读约束）
        if (def.id == "combo1" && combo1Streak >= combo1MaxStreak) return 0f;

        // 反复读惩罚：最近 recencyWindow 次出招里出现过就乘 recencyPenalty
        int n = Mathf.Min(recencyWindow, recentSkills.Count);
        for (int i = 0; i < n; i++)
            if (recentSkills[i] == def.id) w *= recencyPenalty;

        return Mathf.Max(0f, w);
    }

    private Health PlayerHealthRef
    {
        get
        {
            if (cachedPlayerHealth == null && PlayerRef != null)
                cachedPlayerHealth = PlayerRef.GetComponentInChildren<Health>();
            return cachedPlayerHealth;
        }
    }

    /// <summary>组装条件求值上下文（BossWeightMod / BossPhase 共用）。</summary>
    private BossSkillTable.EvalContext BuildEvalContext(float dist)
    {
        var ctx = new BossSkillTable.EvalContext
        {
            playerHitStreak = playerHitStreak,
            bossHpRatio = bossHealth != null ? (float)bossHealth.GetCurrentHealth() / Mathf.Max(1, bossHealth.maxHealth) : 1f,
            playerHpRatio = 1f,
            playerDist = dist,
        };
        var ph = PlayerHealthRef;
        if (ph != null) ctx.playerHpRatio = (float)ph.GetCurrentHealth() / Mathf.Max(1, ph.maxHealth);
        return ctx;
    }

    /// <summary>
    /// P1 阶段刷新：按 BossPhase 表条件（表序即优先级，第一个成立者生效）选阶段，
    /// 并套用它的决策间隔 / 冷却倍率 / 目标距离 / 空档容忍。
    /// 阶段切换时把「剩余冷却」按倍率比例缩放 ⇒ 半血那一刻立刻变凶，不用等一招走完。
    /// </summary>
    private void RefreshPhase()
    {
        if (skillTable == null) return;

        if (skillTable.phases.Count == 0)
        {
            effTickInterval = tickInterval;
            effCooldownScale = 1f;
            effDesiredDistance = desiredCombatDistance;
            effFallbackDelay = skillTable.fallbackDelay;
            return;
        }

        float dist = PlayerRef != null ? Vector3.Distance(transform.position, PlayerRef.position) : 999f;
        var ctx = BuildEvalContext(dist);

        BossSkillTable.PhaseDef next = null;
        for (int i = 0; i < skillTable.phases.Count; i++)
        {
            var p = skillTable.phases[i];
            if (skillTable.EvalCondition(p.conditionId, p.threshold, ctx)) { next = p; break; }
        }
        if (next == null) next = skillTable.phases[skillTable.phases.Count - 1]; // 兜底：最后一个阶段

        if (next != currentPhase)
        {
            float oldScale = currentPhase != null && currentPhase.cooldownScale > 0f ? currentPhase.cooldownScale : 1f;
            float newScale = next.cooldownScale > 0f ? next.cooldownScale : 1f;
            if (currentPhase != null && Mathf.Abs(oldScale - newScale) > 0.0001f)
            {
                float k = newScale / oldScale;
                cdCombo1 *= k; cdSpike *= k; cdJump *= k; cdWhirl *= k; cdFocus *= k; cdDefense *= k;
            }
            currentPhase = next;
            dashUsedInPhase = 0;   // 新阶段重新给大位移次数
            Debug.Log("[BossAI] 阶段 → " + next.id + "（决策间隔 " + next.tickInterval.ToString("0.##")
                + "s / 冷却×" + newScale.ToString("0.##") + " / 目标距离 " + next.desiredDistance.ToString("0.##")
                + "m / 空档容忍 " + next.fallbackDelay.ToString("0.##") + "s）");
        }

        effTickInterval = next.tickInterval > 0f ? next.tickInterval : tickInterval;
        effCooldownScale = next.cooldownScale > 0f ? next.cooldownScale : 1f;
        effDesiredDistance = next.desiredDistance > 0f ? next.desiredDistance : desiredCombatDistance;
        effFallbackDelay = next.fallbackDelay > 0f ? next.fallbackDelay : skillTable.fallbackDelay;
    }

    /// <summary>当前失衡期轮换序列：阶段配了就用阶段的，否则用 BossAI 表的。</summary>
    private System.Collections.Generic.List<string> ActiveImbalanceSequence
    {
        get
        {
            if (skillTable == null) return null;
            if (currentPhase != null && currentPhase.hasImbalanceSequence && currentPhase.imbalanceSequence.Count > 0)
                return currentPhase.imbalanceSequence;
            return skillTable.imbalanceSequence;
        }
    }

    /// <summary>
    /// 空档计时 / 兜底：本次决策成功出招则清零；否则累加。
    /// 超过「阶段空档容忍」后从权重池里无视冷却抽一个（限频 fallbackMinInterval），池空才用 fallbackSkill。
    /// </summary>
    private void HandleIdleTimer(bool attacked)
    {
        if (attacked) { idleTimer = 0f; return; }

        idleTimer += effTickInterval > 0f ? effTickInterval : tickInterval;
        if (idleTimer < effFallbackDelay) return;

        idleTimer = 0f;
        if (Time.time - lastFallbackTime < fallbackMinInterval)
        {
            if (debugDecision) Debug.Log("[BossAI] 空档兜底被限频跳过（距上次 " + (Time.time - lastFallbackTime).ToString("0.0") + "s）");
            return;
        }
        lastFallbackTime = Time.time;

        float dist = PlayerRef != null ? Vector3.Distance(transform.position, PlayerRef.position) : farDistance;
        var ctx = BuildEvalContext(dist);
        var pool = new System.Collections.Generic.List<BossSkillTable.SkillDef>();
        var weights = new System.Collections.Generic.List<float>();
        float total = 0f;
        foreach (var kv in skillTable.skills)
        {
            float w = EffectiveWeight(kv.Value, ctx);
            if (w <= 0f) continue;
            pool.Add(kv.Value); weights.Add(w); total += w;
        }

        string id = skillTable.fallbackSkill;
        if (pool.Count > 0)
        {
            float roll = Random.Range(0f, total);
            id = pool[pool.Count - 1].id;
            for (int i = 0; i < pool.Count; i++) { roll -= weights[i]; if (roll < 0f) { id = pool[i].id; break; } }
        }

        FireSkill(id, dist);
        logPool = "fallback";
        WriteDecisionLog("fallback:" + id, dist);
        if (debugDecision) Debug.Log($"[BossAI] 空档 {effFallbackDelay:0.#}s 触发兜底: {id}");
    }

    /// <summary>丢弃走位意图（受击 / 失衡 / 压制 / 清参时调用）。</summary>
    private void CancelPendingIntent()
    {
        pendingSkill = null;
        pendingTimer = 0f;
    }

    // ===== P0 走位 =====

    /// <summary>
    /// 慢步走位：径向维持目标战斗距离 + 切向绕圈。
    /// 有 pendingSkill 时目标距离改为"该招的距离档" ⇒ 为了放招而站到能放它的位置。
    /// </summary>
    private void CombatMove(float dt)
    {
        if (PlayerRef == null) return;

        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0f;
        float d = toPlayer.magnitude;
        if (d < 0.001f) return;

        float targetDist = effDesiredDistance > 0f ? effDesiredDistance : desiredCombatDistance;
        if (pendingSkill != null && skillTable != null
            && skillTable.skills.TryGetValue(pendingSkill, out var pendDef))
        {
            targetDist = Mathf.Clamp(d, pendDef.minDist, pendDef.maxDist);
        }
        float err = d - targetDist;                       // >0 太远，<0 太近

        // ===== 滑步位移动画（P0）=====
        // 位移全部交给动画 root motion（见 OnAnimatorMove 的 Dodge 分支），不再脚本硬推：
        //   ① 有走位意图且距离差够大 → 径向滑步（太近后撤 Slide_B / 太远前滑 Slide_F）
        //   ② 没有走位意图 → 左右滑步换位（替代脚本切向绕圈那种"慢步动画+平移"的滑步观感）
        // 限次：repositionCooldown + repositionMaxPerPhase（阶段切换归零）——不许 BOSS 一直滑。
        if (pendingSkill != null && Mathf.Abs(err) > repositionMinGap && TryStartSlide(err))
            return;
        if (pendingSkill == null && d < dodgeCrowdedDistance && TryStartSideSlide())
            return;

        MoveToDistance(targetDist, dt);
        CircleAroundPlayer(dt);
    }

    /// <summary>
    /// 是否正在播滑步位移动画（DodgeL/R/B/F）。
    /// </summary>
    private bool IsDodging()
    {
        if (animator == null) return false;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        return h == DodgeLHash || h == DodgeRHash || h == DodgeBHash || h == DodgeFHash;
    }

    /// <summary>
    /// 滑步次数闸门：冷却 + 本阶段次数上限。阶段切换时 dashUsedInPhase 归零（见 RefreshPhase）。
    /// </summary>
    private bool SlideBudgetReady()
    {
        if (animator == null) return false;
        // 禁止滑步（用户口径 2026-10-18）：失衡窗口内一律不播滑步/换位位移
        // （失衡分支本身不做决策，这里是硬闸——任何路径都别想在失衡期滑出去）
        if (imbalanceTimer > 0f) return false;
        if (repositionCooldown > 0f && Time.time - lastDashTime < repositionCooldown) return false;
        if (dashUsedInPhase >= repositionMaxPerPhase) return false;
        return !IsDodging();
    }

    private void FireSlide(int trig, string dirName, string why)
    {
        // 先清掉其它三个滑步 Trigger：避免"设了但当前状态没有可用出边"时被锁存，
        // 等 BOSS 回到慢步才突然补一次滑步
        animator.ResetTrigger(DoDodgeLHash);
        animator.ResetTrigger(DoDodgeRHash);
        animator.ResetTrigger(DoDodgeBHash);
        animator.ResetTrigger(DoDodgeFHash);
        animator.SetTrigger(trig);
        lastDashTime = Time.time;
        slideTravelled = 0f;
        dashUsedInPhase++;
        if (debugDecision)
            Debug.Log("[BossAI] 滑步 " + dirName + "（" + why + "）本阶段第 " + dashUsedInPhase
                      + "/" + repositionMaxPerPhase + " 次");
    }

    /// <summary>
    /// 为够到某招的距离档而滑步：太远 → 前滑步（Slide_F）贴近；太近 → 后撤步（Slide_B）拉开；
    /// 距离差不大 → 左右滑步（Slide_L / Slide_R）换位。
    /// </summary>
    private bool TryStartSlide(float err)
    {
        if (!SlideBudgetReady()) return false;
        // 径向优先：缺距离就后撤、差距离就前滑——方向有明确目的，不做无意义横移
        if (err > 0f) { FireSlide(DoDodgeFHash, "前滑步", "太远→" + pendingSkill); return true; }
        FireSlide(DoDodgeBHash, "后撤步", "太近→" + pendingSkill);
        return true;
    }

    /// <summary>
    /// 无走位意图时的左右滑步换位：BOSS 不再站着"滑步平移"，而是真的播侧移滑步动画。
    /// </summary>
    private bool TryStartSideSlide()
    {
        if (!SlideBudgetReady()) return false;
        FireSlide(Random.value < 0.5f ? DoDodgeLHash : DoDodgeRHash, "横向滑步", "脱离贴脸");
        return true;
    }

    /// <summary>
    /// 径向控距：朝目标距离移动（远了靠近、近了后撤），死区内不动（避免抖动）。
    /// 走 CharacterController.Move 让地面检测/碰撞生效。
    /// </summary>
    private void MoveToDistance(float targetDist, float dt)
    {
        Vector3 toPlayer = PlayerRef.position - transform.position;
        toPlayer.y = 0f;
        float d = toPlayer.magnitude;
        if (d < 0.001f) return;

        float err = d - targetDist;                 // >0 太远，<0 太近
        // 有走位意图时用极小死区：意图要求"精确进到档内"，用常规死区会出现
        // "差值 0.3m < 死区 0.4m → 一动不动 → 意图超时"的空转（实测每次白站 2 秒）
        float tol = pendingSkill != null ? 0.05f : keepDistanceTolerance;
        if (Mathf.Abs(err) <= tol) return;

        float step = Mathf.Min(keepDistanceSpeed * dt, Mathf.Abs(err));
        MoveViaController(toPlayer.normalized * (err > 0f ? step : -step));
    }

    // ---- 连段发起（均先对准玩家再触发） ----

    private void StartSpike()
    {
        NoteSkillStarted("spike");
        animator.ResetTrigger(doSpikeHash);
        animator.SetTrigger(doSpikeHash);
        cdSpike = spikeCooldown;
        combo1Streak = 0; // 出了其它招，重置 combo1 连续计数
        Log("突刺 Spike", Vector3.Distance(transform.position, PlayerRef.position));
    }

    private void StartDefense()
    {
        NoteSkillStarted("defense");
        cdDefense = defenseCooldown;
        animator.ResetTrigger(doDefenseHash);
        animator.SetTrigger(doDefenseHash);
        Log("防御 Defense", Vector3.Distance(transform.position, PlayerRef.position));
    }

    private void StartCombo1()
    {
        NoteSkillStarted("combo1");
        // 慢步→Combo1 已改为 comboSelect==1 条件触发，由 AI 主动发起
        animator.SetInteger(attackIndexHash, 0);
        animator.SetInteger(comboSelectHash, 1);
        cdCombo1 = combo1Cooldown;
        combo1Streak++;
        Log("普攻 Combo1", Vector3.Distance(transform.position, PlayerRef.position));
    }

    private void StartJumpAttack()
    {
        NoteSkillStarted("jump");
        animator.SetInteger(attackIndexHash, 0);
        animator.SetInteger(comboSelectHash, 5);
        cdJump = jumpAttackCooldown;
        combo1Streak = 0; // 出了其它招，重置 combo1 连续计数
        Log("跳攻 JumpAttack", Vector3.Distance(transform.position, PlayerRef.position));
    }

    private void StartWhirlwind()
    {
        NoteSkillStarted("whirl");
        // 龙卷链全触发器化：doWhirlwind 触发"慢步/ApproachLoop → Pick&Slashx2"入边
        // （即时出边，同帧消费），doWhirlChain 由状态切换检测布防，触发链尾边
        // "Pick&Slashx2(0.99) → SteelWhirlwind"。触发器锁存到消费、用后自动复位，
        // 不受决策窗口清参影响，也根除 comboSelect=9 残留自持循环。
        animator.SetInteger(attackIndexHash, 0);
        animator.SetInteger(comboSelectHash, 0);
        animator.ResetTrigger(doWhirlChainHash);
        animator.SetTrigger(doWhirlwindHash);
        cdWhirl = whirlwindCooldown;
        combo1Streak = 0; // 出了其它招，重置 combo1 连续计数
        Log("龙卷 SteelWhirlwind(双上挑前置)", Vector3.Distance(transform.position, PlayerRef.position));
    }

    private void StartFocusR()
    {
        NoteSkillStarted("focus");
        animator.SetInteger(attackIndexHash, 0);
        animator.SetInteger(comboSelectHash, 3); // comboSelect==3 → FocusEnergyFromIdleR（R手下砸）
        cdFocus = focusEnergyCooldown;
        combo1Streak = 0; // 出了其它招，重置 combo1 连续计数
        // 蓄力音不放这里：BossFocusAttack.WAV 是低频重击（起手即炸、1.58s 衰减），
        // 由 GreatSwordComboEvents 的招式分派表在 FocusR_Attack02/08 的伤害帧播放；
        // 在这里再放会与伤害帧那次叠成双重击。
        Log("蓄力 R手下砸 FocusEnergyFromIdleR", Vector3.Distance(transform.position, PlayerRef.position));
    }

    // ===== 空中攻击 AirAttack（血量线下只放一次） =====

    /// <summary>
    /// 启动空中攻击（只有真正启动成功才消费「只放一次」）。
    /// 失败时不置 airAttackUsed、也不置发招锁，下一次决策窗口会重试。
    /// </summary>
    private bool StartAirAttack()
    {
        if (airAttackCtrl == null) airAttackCtrl = GetComponent<BossAirAttackController>();
        if (airAttackCtrl == null)
        {
            Debug.LogError("[BossAI] 缺少 BossAirAttackController 组件，空中攻击无法释放");
            return false;
        }
        BossSkillTable.SkillDef d01 = GetBladeDef("airAttack01");
        BossSkillTable.SkillDef d02 = GetBladeDef("airAttack02");
        if (!airAttackCtrl.Begin(d01, d02))
        {
            if (!airAttackBeginWarned)
            {
                airAttackBeginWarned = true;
                Debug.LogWarning("[BossAI] 空中攻击 Begin 失败（检查 BOSS 是否已在空中/组件是否启用）——保留未使用状态，下一次决策会重试");
            }
            return false;
        }
        airAttackUsed = true;          // 只有真正启动成功才消费（被打断也算已消费，不重试）
        NoteSkillStarted("airAttack");
        Log("空中攻击 AirAttack", Vector3.Distance(transform.position, PlayerRef.position));
        return true;
    }

    /// <summary>取 BossSkills 表里某组剑刃参数（缺组返回 null → 空中控制器用代码兜底）。</summary>
    private BossSkillTable.SkillDef GetBladeDef(string id)
    {
        if (skillTable == null || string.IsNullOrEmpty(id)) return null;
        BossSkillTable.SkillDef def;
        return skillTable.skills.TryGetValue(id, out def) ? def : null;
    }

    /// <summary>
    /// 空中序列结束/中断回调（BossAirAttackController 调用）：释放发招锁，交还 AI 决策。
    /// 正常流程里 attackCommanded 在进入空中状态那一帧就被 !IsInDecisionWindow() 清掉了；
    /// 这个回调是异常路径（Play 失败/中断/组件禁用）的保险，防「发招锁永久锁死」。
    /// </summary>
    public void NotifyAirAttackEnded()
    {
        attackCommanded = false;
        airAttackPending = false;
        tickTimer = 0f;
    }

    /// <summary>
    /// 空中失衡倒地/起身收场回调（BossAirAttackController 调用）：交还失衡序列。
    /// </summary>
    public void NotifyAirImbalanceLanded()
    {
        imbalanceEntryHurtLock = false;
        imbalanceInterrupted = false;
        imbalanceSequenceRoutine = null;
        tickTimer = 0f;
    }

    /// <summary>调试用：立刻放一次空中攻击（无视血量与战斗状态；仍受「只放一次」限制）。</summary>
    public void DebugPlayAirAttackOnce()
    {
        if (airAttackUsed)
        {
            Debug.LogWarning("[BossAI] 空中攻击本场已释放过（只放一次）");
            return;
        }
        if (!StartAirAttack()) Debug.LogWarning("[BossAI] 调试空中攻击启动失败");
    }

    /// <summary>空中攻击是否正在进行（空中序列或空中失衡倒地/起身）。</summary>
    public bool IsAirAttackActive
    {
        get
        {
            return airAttackCtrl != null
                && (airAttackCtrl.IsAirborne || airAttackCtrl.IsAirImbalanceActive);
        }
    }

    /// <summary>
    /// 快步前进接近：超出攻击侦测范围时，进入 Approach 状态（Walk_Loop_Root 带 root motion 位移），
    /// 播完回慢步再由 AI 判断是否进入攻击范围。不占用攻击冷却。
    /// </summary>
    private void StartApproach()
    {
        animator.SetInteger(comboSelectHash, 2); // comboSelect==2 → SlowWalk 出边进入 Approach
        if (debugDecision)
        {
            Debug.Log($"[BossAI] 快步接近 Approach (距离 {Vector3.Distance(transform.position, PlayerRef.position):0.0}m)");
        }
    }

    private void Log(string what, float dist)
    {
        if (debugDecision)
        {
            Debug.Log($"[BossAI] 决策: {what}  (距离 {dist:0.0}m)");
        }
    }

    // ===================== 决策日志（探针：纯观测，不参与任何决策） =====================
    // 目的：把「为什么出这一招」完整落盘，供离线统计。关掉不影响战斗。
    //   decision_*.csv = 每次决策 tick 一行（距离/档位/阶段/冷却/槽位/候选权重/最终出招/是否卡槽）
    //   state_*.csv    = 每次 Animator 状态切换一行（判断「选中的招到底播没播出来」+ 各状态停留时长）
    // 输出目录：<项目根>/Probe/BossAILog/（放在 Assets 之外，Unity 不会清 Temp 时一起删掉）
    private const string DecisionCsvHeader =
        "t,dt,no,atkNo,sinceAtk,reason,dist,band,phase,bossHpPct,playerHpPct,state," +
        "cdC,cdS,cdJ,cdW,cdF,cdD,combo1Streak,idle," +
        "pool,poolPhase,pending,candidates,totalWeight,poolEmpty,chosen,attacked," +
        "gateC1,gateSpike,gateJump,gateFocus,gateWhirl";

    private const string StateCsvHeader =
        "t,dur,from,to,skill,dist,band,bossHpPct,phase,lastChosen,chosenAge";

    private static System.Collections.Generic.Dictionary<int, string> stateNames;

    private void EnsureStateNames()
    {
        if (stateNames != null) return;
        stateNames = new System.Collections.Generic.Dictionary<int, string>();
        string[] names =
        {
            "Idle", "EquipAndTurnToPlayer", "Die",
            "SlowWalk_Left", "SlowWalk_Right", "Approach", "ApproachStart", "ApproachLoop",
            "DodgeL", "DodgeR", "DodgeB", "DodgeF",
            "Hit", "HitB", "HitL", "HitR",
            "Combo1_Attack01", "Combo1_Attack02", "Combo1_Attack03", "Combo1_Attack08",
            "SpikeAttack11", "TurnBackExecution2",
            "Pick&Slashx2", "Whirl_Start", "Whirl_Loop", "Whirl_End",
            "FocusEnergy_Attack01", "FocusR_Start", "FocusR_Loop", "FocusR_Attack02", "FocusR_Attack08",
            "Jump_SpAttack2", "Jump_Sweep",
            "Slide_B", "Defense_Start", "Defense_Loop", "Defense_Hit",
            "CounterAttack", "Defense_Broken", "Defense_End",
            // 空中攻击（脚本 Play 直驱，无 transition；Falldown 两态仅用于失衡倒地/起身）
            "AirJump_Start", "AirJump_Loop", "AirJump_End", "AirAttack01", "AirAttack02",
            "AirFalldown_Start", "AirFalldown_End",
        };
        foreach (var n in names) stateNames[Animator.StringToHash(n)] = n;
    }

    private void StartDecisionLog()
    {
        if (logsInitialized) return;
        logsInitialized = true;
        try
        {
            EnsureStateNames();
            string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
            string dir = System.IO.Path.Combine(root, "Probe", "BossAILog");
            System.IO.Directory.CreateDirectory(dir);
            string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var bom = new System.Text.UTF8Encoding(true);   // BOM：Excel 打开中文表头不乱码
            if (logDecisionCsv)
            {
                decisionLogPath = System.IO.Path.Combine(dir, "decision_" + stamp + ".csv");
                System.IO.File.WriteAllText(decisionLogPath, DecisionCsvHeader + System.Environment.NewLine, bom);
                Debug.Log("[BossAI][Log] 决策日志 → " + decisionLogPath);
            }
            if (logStateCsv)
            {
                stateLogPath = System.IO.Path.Combine(dir, "state_" + stamp + ".csv");
                System.IO.File.WriteAllText(stateLogPath, StateCsvHeader + System.Environment.NewLine, bom);
                Debug.Log("[BossAI][Log] 状态日志 → " + stateLogPath);
            }
            lastStateChangeTime = Time.time;
            if (animator != null) lastLoggedStateHash = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[BossAI][Log] 初始化失败（日志关闭，战斗不受影响）：" + e.Message);
        }
    }

    private void AppendLog(string path, string line)
    {
        if (path == null || logWriteFailures >= 5) return;
        try { System.IO.File.AppendAllText(path, line + System.Environment.NewLine); }
        catch (System.Exception e)
        {
            logWriteFailures++;
            Debug.LogWarning("[BossAI][Log] 写入失败(" + logWriteFailures + "/5)：" + e.Message
                + (logWriteFailures >= 5 ? " —— 已停止写日志（CSV 可能正被 Excel 占用）" : ""));
        }
    }

    private static string Num(float v)
    {
        return v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
    }

    private void NoteSkillStarted(string id)
    {
        attackNo++;
        lastAttackStartTime = Time.time;
        lastChosenSkill = id;
        // 招式伤害倍率：出招瞬间按 BossSkills 表写进 BattleAttributes，
        // 命中结算（HitboxController → BattleAttributes.GetDamage）时读取。
        // 放在这里而不是按 Animator 状态切换写：失衡序列/展示/调试发招不经过 Update 的状态检测，
        // 但六条出招入口（StartCombo1/Spike/Jump/Whirl/Focus/Defense）全部都会经过 NoteSkillStarted。
        ApplySkillDamageMultiplier(id);
    }

    /// <summary>
    /// 把 BossSkills 表里该招式的「伤害倍率」写到 BOSS 的 BattleAttributes（每次出招覆盖写，天然防残留）。
    /// 表里没配该键 / 招式ID 为空 / 未找到组件 → 归一为 1。
    /// ★ 2026-10-22：「倍率招式」名单（SkillDef.multiplierStates）非空时，倍率**只在这些动画状态里生效**——
    /// 出招瞬间先写 ×1，进入名单内状态时由 CheckAttackStartTurn → ApplyStateDamageMultiplier 写回倍率，
    /// 离开名单内的状态（如蓄力下砸之后的派生斩）自动恢复 ×1。名单为空 = 整条招式链吃倍率（旧行为）。
    /// </summary>
    private void ApplySkillDamageMultiplier(string skillId)
    {
        if (bossBattleAttributes == null)
            bossBattleAttributes = GetComponentInChildren<Script.Base.BattleAttribute.BattleAttributes>(true);
        if (bossBattleAttributes == null) return;

        float mul = 1f;
        List<string> mulStateNames = null;
        if (skillTable != null && !string.IsNullOrEmpty(skillId)
            && skillTable.skills.TryGetValue(skillId, out var def) && def.damageMultiplier > 0f)
        {
            mul = def.damageMultiplier;
            if (def.multiplierStates != null && def.multiplierStates.Count > 0) mulStateNames = def.multiplierStates;
        }

        activeSkillDamageMultiplier = mul;
        if (mulStateNames == null)
        {
            // 无状态名单：整条招式链吃倍率（旧行为，如 whirl ×0.4）——必须当场写进去，
            // 不能指望 ApplyStateDamageMultiplier（它在名单为空时什么都不做）。
            activeMultiplierStateHashes = null;
            bossBattleAttributes.SetDamageMultiplier(mul);
        }
        else
        {
            activeMultiplierStateHashes = new HashSet<int>();
            foreach (var n in mulStateNames)
                activeMultiplierStateHashes.Add(Animator.StringToHash(n));

            // 出招瞬间的初值：按「当前状态是否在名单内」决定，通常是 ×1（还在慢步窗口/起手）
            ApplyStateDamageMultiplier(CurrentStateHash());
        }

        if (debugDecision && Mathf.Abs(mul - 1f) > 0.0001f)
        {
            Debug.Log("[BossAI] 招式伤害倍率 " + skillId + " = ×" + mul.ToString("0.###")
                + (mulStateNames == null ? "（整条招式链）" : "（只作用于状态：" + string.Join(",", mulStateNames) + "）"));
        }
    }

    /// <summary>
    /// 按「当前动画状态」刷新写入 BattleAttributes 的伤害倍率（有「倍率招式」名单时才起作用）：
    /// 状态在名单内 → 写招式倍率；不在名单内 → 归一为 ×1（这就是「蓄力下砸之后的攻击是普通伤害」）。
    /// 名单为空时什么都不做（保留出招瞬间写入的值）。
    /// 调用点：CheckAttackStartTurn（状态切换检测，全工程唯一的状态切换副作用入口）。
    /// </summary>
    private void ApplyStateDamageMultiplier(int stateHash)
    {
        if (activeMultiplierStateHashes == null || activeMultiplierStateHashes.Count == 0) return;
        if (bossBattleAttributes == null) return;
        float mul = activeMultiplierStateHashes.Contains(stateHash) ? activeSkillDamageMultiplier : 1f;
        bossBattleAttributes.SetDamageMultiplier(mul);
        if (debugDecision)
            Debug.Log("[BossAI] 状态伤害倍率 " + StateName(stateHash) + " = ×" + mul.ToString("0.###"));
    }

    private void ResetDecisionSnapshot()
    {
        logPool = ""; logPending = "";
        logCandidates = ""; logTotalWeight = ""; logChosen = "";
        logEmptySlot = false; logAttacked = false;
    }

    private float BossHpPct()
    {
        return bossHealth != null ? (float)bossHealth.GetCurrentHealth() / Mathf.Max(1, bossHealth.maxHealth) : -1f;
    }

    private float PlayerHpPct()
    {
        if (PlayerRef == null) return -1f;
        var h = PlayerRef.GetComponentInChildren<Health>();
        return h != null ? (float)h.GetCurrentHealth() / Mathf.Max(1, h.maxHealth) : -1f;
    }

    private float CdOf(string id)
    {
        switch (id)
        {
            case "combo1": return cdCombo1;
            case "spike": return cdSpike;
            case "jump": return cdJump;
            case "whirl": return cdWhirl;
            case "focus": return cdFocus;
            case "defense": return cdDefense;
            case "airAttack": return 0f;   // 一次性招式：冷却恒 0（仅决策日志展示）
            default: return -1f;
        }
    }

    /// <summary>人类可读距离档（按决策阈值切，非招式"可用档位"语义）。</summary>
    private string BandOf(float d)
    {
        if (d < 0f) return "";
        if (d <= closeDistance) return "贴";
        if (d <= midDistance) return "近";
        if (d <= farDistance) return "中";
        return "远";
    }

    /// <summary>招式"距离档位"是否放行（不含冷却）——用来直接验证 spike/whirl 被距离门锁死的假设。</summary>
    private string RangeGate(string id, float dist)
    {
        if (skillTable == null || !skillTable.skills.TryGetValue(id, out var def)) return "?";
        return BossSkillTable.DistanceMatches(def, dist) ? "1" : "0";
    }

    /// <summary>
    /// 【仅决策日志用】Animator 状态 → 招式ID，比 StateToSkillId 多覆盖 jump/defense。
    /// 不动 StateToSkillId：它还喂给 GetMaxMoveForState / IsInAttackAction，改它会动到位移与突刺反制的战斗行为。
    /// </summary>
    private string StateToLogSkill(int h)
    {
        if (h == JumpSpAttack2Hash || h == JumpSweepHash) return "jump";
        if (h == SlideBHash || h == DefenseStartHash || h == DefenseLoopHash || h == DefenseHitHash
            || h == CounterAttackHash || h == DefenseBrokenHash || h == DefenseEndHash) return "defense";
        return StateToSkillId(h);
    }

    private string CurrentStateName()
    {
        if (animator == null) return "";
        return StateName(animator.GetCurrentAnimatorStateInfo(0).shortNameHash);
    }

    private static string StateName(int hash)
    {
        if (stateNames == null) return "#" + hash;
        return stateNames.TryGetValue(hash, out var n) ? n : ("#" + hash);
    }

    private void WriteDecisionLog(string reason, float dist)
    {
        if (!logDecisionCsv || decisionLogPath == null) return;
        float now = Time.time;
        float hp = BossHpPct();
        float php = PlayerHpPct();
        string phase = (hp >= 0f && hp < 0.5f) ? "2" : "1";
        var sb = new System.Text.StringBuilder(320);
        sb.Append(Num(now)).Append(',')
          .Append(Num(now - lastDecisionTime)).Append(',')
          .Append(decisionNo + 1).Append(',')
          .Append(attackNo).Append(',')
          .Append(lastAttackStartTime < 0f ? "-1" : Num(now - lastAttackStartTime)).Append(',')
          .Append(reason).Append(',')
          .Append(Num(dist)).Append(',')
          .Append(BandOf(dist)).Append(',')
          .Append(phase).Append(',')
          .Append(Num(hp * 100f)).Append(',')
          .Append(Num(php * 100f)).Append(',')
          .Append(CurrentStateName()).Append(',')
          .Append(Num(cdCombo1)).Append(',').Append(Num(cdSpike)).Append(',')
          .Append(Num(cdJump)).Append(',').Append(Num(cdWhirl)).Append(',')
          .Append(Num(cdFocus)).Append(',').Append(Num(cdDefense)).Append(',')
          .Append(combo1Streak).Append(',')
          .Append(Num(idleTimer)).Append(',')
          .Append(logPool).Append(',')
          .Append(currentPhase != null ? currentPhase.id : "").Append(',')
          .Append(logPending).Append(',')
          .Append(logCandidates).Append(',')
          .Append(logTotalWeight).Append(',')
          .Append(logEmptySlot ? "1" : "0").Append(',')
          .Append(logChosen).Append(',')
          .Append(logAttacked ? "1" : "0").Append(',')
          .Append(RangeGate("combo1", dist)).Append(',')
          .Append(RangeGate("spike", dist)).Append(',')
          .Append(RangeGate("jump", dist)).Append(',')
          .Append(RangeGate("focus", dist)).Append(',')
          .Append(RangeGate("whirl", dist));
        decisionNo++;
        lastDecisionTime = now;
        AppendLog(decisionLogPath, sb.ToString());
    }

    private void LogStateTick()
    {
        if (!logStateCsv || stateLogPath == null || animator == null) return;
        int h = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (h == lastLoggedStateHash) return;
        float now = Time.time;
        float hp = BossHpPct();
        float dist = PlayerRef != null ? Vector3.Distance(transform.position, PlayerRef.position) : -1f;
        string skill = StateToLogSkill(h) ?? "";
        var sb = new System.Text.StringBuilder(160);
        sb.Append(Num(now)).Append(',')
          .Append(Num(now - lastStateChangeTime)).Append(',')
          .Append(StateName(lastLoggedStateHash)).Append(',')
          .Append(StateName(h)).Append(',')
          .Append(skill).Append(',')
          .Append(Num(dist)).Append(',')
          .Append(BandOf(dist)).Append(',')
          .Append(Num(hp * 100f)).Append(',')
          .Append((hp >= 0f && hp < 0.5f) ? "2" : "1").Append(',')
          .Append(lastChosenSkill).Append(',')
          .Append(lastAttackStartTime < 0f ? "-1" : Num(now - lastAttackStartTime));
        lastLoggedStateHash = h;
        lastStateChangeTime = now;
        AppendLog(stateLogPath, sb.ToString());
    }
    // ===================== 决策日志结束 =====================

    /// <summary>
    /// 调试探针（临时）：写 Temp/debug_probe_log.txt，排查开局首刺等调试流程。
    /// </summary>
    private void DebugProbe(string msg)
    {
        try
        {
            string dir = System.IO.Path.Combine(System.IO.Directory.GetParent(Application.dataPath).FullName, "Temp");
            string path = System.IO.Path.Combine(dir, "debug_probe_log.txt");
            string line = "t=" + Time.time.ToString("0.000") + " " + msg;
            System.IO.File.AppendAllText(path, line + System.Environment.NewLine);
        }
        catch (System.Exception) { }
    }
}
