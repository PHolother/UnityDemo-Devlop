using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 玩家格挡/招架控制器（右键按住格挡）。
/// 裁决（由 CombatHandler.HandleHit 在 AddHurtGain/ApplyDamage 之前前置询问——红线①先改判后结算）：
/// - 招架：窗口内吃到命中 → 当帧改判招架（体力-5/战意+20/伤害0/播招架动画）。
///   两个窗口（均表控、缩放时间 Time.time，与 Animator 同受 timeScale 影响，松开重按重置）：
///   parryRejudgeWindow=首次改判窗口（本次格挡尚未成功裁决过时自起格挡计时）；
///   autoParryWindow=自动招架窗口（自上次成功裁决滚动计时，命中即刷新、次数不限——高频连击全招架）。
/// - 格挡成功：窗口外且正面来招 → 体力 -= 本次实际伤害 × blockStaminaPerDamage（PlayerDefense 表，默认 1.5）/ 战意+5 / 伤害0，播 Hit01。
///   例外：BOSS 刀气是穿甲攻击（2026-10-25 用户定案）——格挡成功仍扣固定「格挡穿甲伤害」（默认 7），
///   那一份走 Health.TakeChipDamage：只出受伤红边，不播受击、不进硬直、不打断格挡。
/// - 破防：格挡预检体力不足 → Broken + DisableControl+（禁移动/攻击/技能/闪避）+ 脚本击退；
///   锁随 Broken 动画存续（时长完全由动画决定，唯一调参 guardBreakAnimSpeed），单锁单释。
/// - 失败：背面来招（dot&lt;0，BossDefenseController 同口径）或未格挡 → 原受击链零改动。
/// 优先级短路：招架 &gt; 格挡成功 &gt; 破防 &gt; 受击。
/// 招架动画：ResolveParryStateName(impactTypeId)——冲击力编号接口已留（当前恒为"未编号"→默认 Parry01），
/// 映射表由未来的冲击力编号项目填，本组件不建表、不做冲击力数值逻辑。
/// 移动：Block_Locomotion 2D BlendTree（MoveX/MoveY），root motion 驱动；
/// 格挡状态组全部收在子状态机 Defense 内（CrossFade 走 Base Layer.Defense.X 全路径）；
/// 锁定时朝向脚本强制对 BOSS（防御动画旋转已烘焙不冲突），BlendTree 参数从 BOSS 相对系分解；
/// 未锁定与正常移动同款：身体转向相机系移动方向，参数按身体系分解——移动方向与正常移动无差别。
/// 破防击退（方案甲）：Broken 的 XZ 位移烘焙掉，脚本按 normalizedTime 推 0.7m（快出慢收），
/// 时长随动画速度同比例缩放，卡肉冻结时同步停。
/// 反应重复（定稿）：反应动画（BlockHit/Parry*）开始即 DisableControl+（禁移动/攻击/技能/大招/闪避），
/// Parry01/Parry03 在 45f 动画事件提前解锁（FinishParryReaction，恢复行动可接反击），BlockHit 播完解锁；
/// 反应期间再命中=无论右键是否按住，按当前反应类型全额重跑（重播动画+档位数值+招架 BOSS 反馈），
/// 自动招架窗口外的命中落到格挡成功（反应动画仍在播也改判）；反应开始/结束 Y 平面直贴校准敌向（防绕背）。
/// 松键取消（2026-10-15 定稿「格挡取消手感」）：松键当帧清反应锁并 CrossFade 回 Locomotion
/// （guardExitDuration＝举起动画时长），**不再等反应动画播完** ⇒ 松键即可攻击/技能/闪避/大招；
/// 未消费的格挡预输入一并作废（按了就松，不该在攻击段末又冒出守姿）。
/// 预输入（定稿）：攻击连段中按下右键进 buffer（0.3s，与普攻 buffer 同款），攻击段结束自动起格挡，
/// 短按松键靠窗口、长按靠持续检测；持续检测=右键按住期间互斥全部解除的第一帧直接补起格挡（按住即守姿）；
/// 格挡中按下攻击=立刻打断格挡起 A1（NotifyAttackBreak 只放锁，出动画走 Defense→A1 触发器过渡 0.25s）。
/// </summary>
public class PlayerGuardController : MonoBehaviour
{
    public enum GuardVerdict { Fail = 0, Parry, Block, Broken }

    [Header("格挡/招架（PlayerDefense 表）")]
    [Tooltip("首次改判窗口（秒）：自按下右键起算，本次格挡尚未成功裁决过时命中即改判招架；成功裁决后的续接由 autoParryWindow 管")]
    public float parryRejudgeWindow = 0.3f;
    [Tooltip("格挡成功体力消耗系数：格挡一次扣的体力 = 本次来招的【实际伤害】× 本系数。\n" +
             "【实际伤害】= HitboxController 传进来的 damage，已经算过 BOSS 招式「伤害倍率」（BossSkills 表）——\n" +
             "所以蓄力下砸这类高倍率招式会按放大后的伤害扣体力（例：15×2=30 伤害 ⇒ 扣 45 体力）。\n" +
             "0 = 格挡不耗体力（只试挡）。配置位置＝Config/PlayerConfig.xlsx → PlayerDefense 表 blockStaminaPerDamage" +
             "（表优先，Inspector 仅兜底）")]
    public float blockStaminaPerDamage = 1.5f;
    [Tooltip("招架体力消耗")]
    public float parryStaminaCost = 5f;
    [Tooltip("格挡成功战意获取")]
    public float blockWillGain = 5f;
    [Tooltip("招架战意获取")]
    public float parryWillGain = 20f;
    [Tooltip("招架成功对 BOSS 附加的失衡值（PlayerDefense 表 parryPoiseDamage；0=不给削韧）——让格挡/招架也参与打失衡")]
    public float parryPoiseDamage = 20f;
    [Tooltip("格挡成功对 BOSS 附加的失衡值（PlayerDefense 表 blockPoiseDamage；0=不给削韧）")]
    public float blockPoiseDamage = 6f;
    [Tooltip("破防脚本击退距离（米）")]
    public float guardKnockbackDistance = 0.7f;
    [Tooltip("破防动画速度（破防时长的唯一调参：锁随动画播完自动解除）")]
    public float guardBreakAnimSpeed = 1.0f;
    [Tooltip("防御期间体力恢复速度百分比（20=原速 20%；格挡/破防期间生效，收招恢复）")]
    public float blockStaminaRegenRate = 20f;
    [Tooltip("收格挡（松键放下）混合时长，秒。口径＝举起动画时长：APose2Defense 片段 0.4s ÷ 该状态动画倍率 1.5 ≈ 0.2667s" +
             "（用户定：松键放下与举起等长；改 Animator 里 APose2Defense 的 Speed 后同步改这里）。" +
             "配置位置＝Player 根 → PlayerGuardController 检视面板（不进 PlayerDefense 表）")]
    [SerializeField] private float guardExitDuration = 0.4f / 1.5f;
    [Tooltip("收格挡混合被动作打断时的截断混合时长（秒）。Animator「过渡进行中不可打断」⇒ 0.267s 的收格挡混合" +
             "会挡住普攻 attacked 触发器（表现＝松键瞬间按攻击要等放下播完才出刀、像预输入）。" +
             "攻击起手时用它把收格挡混合换掉，让普攻自己的过渡立刻接管。配置位置＝同上")]
    [SerializeField] private float guardExitBreakFade = 0.04f;

    [Header("自动招架窗口（高频连击续接）")]
    [Tooltip("自动招架窗口（秒）：自上次成功裁决（招架/格挡）起滚动计时，窗口内的后续命中自动继续招架（次数不限，命中即刷新）；窗口外的命中落到格挡成功——反应动画仍在播也改判")]
    public float autoParryWindow = 0.3f;

    [Header("格挡朝向")]
    [Tooltip("锁定时朝向 BOSS 的转速")]
    [SerializeField] private float guardRotateSpeed = 10f;

    [Header("格挡 BlendTree 参数平滑")]
    [Tooltip("MoveX/MoveY 平滑系数（与 PlayerMove.smoothSpeed 同款指数趋近；越大越跟手，越小待机↔移动过渡越柔）")]
    [SerializeField] private float guardBlendSmooth = 9f;
    private float blendMoveX; // 平滑后的 BlendTree 参数（跨帧状态：待机↔移动权重渐变，消除一帧跳变）
    private float blendMoveY;

    // 运行时状态
    private bool isGuarding;                 // 右键按住、格挡系统激活（含进入动画期间）
    private bool isBroken;                   // DisableControl+ 持锁中（破防）
    private float blockStartTime = -999f;    // 本次格挡建立时刻（首次改判窗口起点）
    private Vector3 knockbackDir;            // 破防击退方向（背向攻击者，破防瞬间固定）
    private Coroutine brokenRoutine;
    private float lastGuardExitTime = -999f; // 泄漏自愈冷却
    private bool isReacting;              // 反应动画（BlockHit/Parry*）进行中：DisableControl+ 持锁
    private bool isRollLocked;            // 翻滚「强力控制」持锁（与破防/反应**互相独立**：不复用 isBroken，避免污染破防语义与体力恢复）
    private string reactionStateName;     // 当前反应状态名（实际解析结果：重复触发重播同一反应）
    private Coroutine reactionRoutine;
    private Vector3 lastAttacker;         // 最近命中攻击者位置（反应结束敌向校准兜底用）
    private int reactionCount;            // 当前反应轮次的重复触发计数（探针用）
    private float lastDefendTime = -999f; // 上次成功裁决时刻（招架/格挡；自动招架窗口起点，起格挡清零）

    [Header("预输入")]
    [Tooltip("格挡预输入窗口（秒）：攻击连段中按下的右键，在攻击段结束后自动起格挡（语义与普攻 attackBufferedDuration 同款）")]
    public float guardBufferedDuration = 0.3f;
    public bool guardBuffered;
    private float guardBufferedStartTime;

    // 组件引用
    private Animator animator;
    private IMovementProvider movementProvider;
    private CharacterController characterController;
    private Script.Base.BattleAttribute.Stamina stamina;
    private Script.Base.BattleAttribute.BattleWill will;
    private TargetingSystem targetingSystem;
    private PlayerAttack attack;
    private PlayerMove playerMove;
    private PlayerDodge playerDodge;
    private PlayerSkill skill;
    private PlayerUltimateSkill ultimate;
    private PlayerHurtController hurt;
    private PlayerParryVFX parryVfx;      // 招架刺爆特效（招架分支懒获取，未挂载=无特效，链路零影响）

    // 状态哈希
    private static readonly int MoveXHash = Animator.StringToHash("MoveX");
    private static readonly int MoveYHash = Animator.StringToHash("MoveY");
    private static readonly int GuardBreakSpeedHash = Animator.StringToHash("GuardBreakSpeed");
    private static readonly int SpeedHash = Animator.StringToHash("Speed");
    private static readonly int APose2DefenseHash = Animator.StringToHash("APose2Defense");
    private static readonly int BlockLocomotionHash = Animator.StringToHash("Block_Locomotion");
    private static readonly int BlockHitHash = Animator.StringToHash("BlockHit");
    private static readonly int GuardBrokenHash = Animator.StringToHash("GuardBroken");
    private static readonly int Parry01Hash = Animator.StringToHash("Parry01");
    private static readonly int Parry03Hash = Animator.StringToHash("Parry03");
    private static readonly int[] BlockStateHashes =
        { APose2DefenseHash, BlockLocomotionHash, BlockHitHash, GuardBrokenHash, Parry01Hash, Parry03Hash };

    // 格挡状态组在子状态机 Defense 内：CrossFade 用全路径（简单名跨子状态机匹配不可靠）。
    // shortNameHash 比较不受嵌套影响，两者并存。
    private const string DefensePathPrefix = "Base Layer.Defense.";
    private static string DefensePath(string stateName) => DefensePathPrefix + stateName;

    /// <summary>格挡激活中（含进入动画期间，判定口径与表现解耦）。</summary>
    public bool IsGuardActive => isGuarding;
    /// <summary>DisableControl+ 持锁中（破防 / 反应动画 / 翻滚强力控制：禁移动/攻击/技能/大招/闪避）。</summary>
    public bool IsControlLocked => isBroken || isReacting || isRollLocked;

    /// <summary>
    /// 硬控锁（破防 / 招架反应）：这两把锁**连翻滚也不放行**。
    /// 翻滚自己的 125f「强力控制」锁（isRollLocked）不算硬控——它正是连续翻滚要放行的闸门
    /// （旧实现用 IsControlLocked 一刀切，导致 125f 之后按 Shift 也被拒 ⇒ 必须走位取消翻滚才能再滚）。
    /// </summary>
    public bool IsHardControlLocked => isBroken || isReacting;

    /// <summary>
    /// 翻滚「强力控制」锁（独立第三把锁，与破防 isBroken / 反应 isReacting 无关）：
    /// 由翻滚动画事件开启（动画开头）、125f 解除。持锁期间各组件入口读 IsControlLocked ⇒
    /// 禁移动/攻击/技能/大招/闪避。不触碰破防 UI 与体力恢复倍率。
    /// </summary>
    public void SetRollControlLock(bool locked)
    {
        if (isRollLocked == locked) return;
        isRollLocked = locked;
        SyncGuardLock();
    }

    // ===== 冲击力类型接口（留钩子不实现编号） =====

    /// <summary>
    /// 冲击力类型 → 招架动画映射。由未来的冲击力编号项目填（值=状态名，未来也可换小列表随机）；
    /// 当前无编号系统，恒走默认 Parry01。填表参考：突刺/下劈→Parry01、上撩→Parry03。
    /// </summary>
    private static readonly Dictionary<string, string> ParryAnimMap = new Dictionary<string, string>
    {
        // 示例：{ "thrust", "Parry01" }, { "overhead", "Parry01" }, { "upswing", "Parry03" },
    };

    /// <summary>按冲击力类型解析招架状态名；未编号/无映射 → 默认 Parry01。</summary>
    private static string ResolveParryStateName(string impactTypeId)
    {
        if (!string.IsNullOrEmpty(impactTypeId) && ParryAnimMap.TryGetValue(impactTypeId, out string stateName))
            return stateName;
        return "Parry01";
    }

    /// <summary>
    /// 冲击力类型读取钩子：当前恒为"未编号"（返回 null）。
    /// 未来冲击力编号项目在 BattleAttributes 上增设类型编号后，从这里读取返回即可。
    /// </summary>
    private static string GetImpactTypeId(GameObject battleAttributeObj)
    {
        return null;
    }

    private void Start()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        characterController = GetComponent<CharacterController>();
        stamina = GetComponentInChildren<Script.Base.BattleAttribute.Stamina>(true);
        will = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>(true);
        targetingSystem = GetComponent<TargetingSystem>();
        attack = GetComponent<PlayerAttack>();
        playerMove = GetComponent<PlayerMove>();
        playerDodge = GetComponent<PlayerDodge>();
        skill = GetComponent<PlayerSkill>();
        ultimate = GetComponent<PlayerUltimateSkill>();
        hurt = GetComponent<PlayerHurtController>();
        animator.SetFloat(GuardBreakSpeedHash, guardBreakAnimSpeed);
    }

    private void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        // 首尾流程闸门：开始界面 / 结算界面不接受格挡输入（GameFlow 未创建时默认 true）
        if (!GameFlowController.GameplayInputAllowed) return;

        // 右键输入（.inputactions 的 Block action 无处理器，直轮询与 E/R 直轮询先例一致）
        var mouse = Mouse.current;
        if (mouse != null)
        {
            if (mouse.rightButton.wasPressedThisFrame) TryEnterGuard();
            // 松键立刻收格挡：反应中也不等反应播完（isReacting 一并纳入松键入口，由 ReleaseGuard 清锁）
            else if (!mouse.rightButton.isPressed && (isGuarding || isReacting)) ReleaseGuard();
        }

        // 持续检测：右键按住期间，互斥全部解除的第一帧（连段收招/硬直结束/闪避落地等）直接补起格挡——
        // 连段中一直按住右键，回到控制即守姿，不受预输入窗口限制；0.3s buffer 只服务"点了就松"的短按。
        // 互斥集合与 TryEnterGuard 完全一致（经它进 EnterGuard，未来加新门只改一处）
        if (mouse != null && mouse.rightButton.isPressed && !isGuarding && !isBroken && !isReacting
            && (attack == null || !attack.IsAttacking)
            && (ultimate == null || !ultimate.IsUltimateActive)
            && (skill == null || !skill.IsSkillActive)
            && (playerDodge == null || !playerDodge.IsRollActionLocked)
            && (hurt == null || !hurt.IsStunned))
        {
            TryEnterGuard();
        }

        CheckGuardBufferTimeout();
        ApplyGuardBuffer();

        if (isGuarding && !isBroken)
        {
            TickGuardFrame();
        }
        else if (!isGuarding && !isBroken && !isReacting && Time.time - lastGuardExitTime > 0.5f) // !isReacting：防 0.5s 自愈把反应动画拦腰切断
        {
            // 泄漏自愈：非格挡期残留在格挡状态组（如退出 CrossFade 被 exit-time 出边抢先）→ 切回 Locomotion
            if (animator != null)
            {
                int cur = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
                foreach (var h in BlockStateHashes)
                {
                    if (cur == h)
                    {
                        animator.CrossFade("Locomotion", 0.2f);
                        lastGuardExitTime = Time.time;
                        GuardProbe("自愈：非格挡期残留格挡状态 → 切回 Locomotion");
                        break;
                    }
                }
            }
        }
    }

    // ===== 进入/退出格挡 =====

    private void TryEnterGuard()
    {
        if (isGuarding || isBroken || isReacting) return; // 反应中按右键不重入 EnterGuard
        if (ultimate != null && ultimate.IsUltimateActive) return; // 与大招互斥（IsUltimateActive 守卫先例）
        if (skill != null && skill.IsSkillActive) return;          // 与突刺互斥
        if (attack != null && attack.IsAttacking)
        {
            StartGuardBuffer(); // 预输入：连段中按右键，攻击段结束后自动起格挡（参数同普攻 buffer）
            return;
        }
        if (playerDodge != null && playerDodge.IsRollActionLocked) return;
        if (hurt != null && hurt.IsStunned) return;
        EnterGuard();
    }

    // ===== 格挡预输入（参考 PlayerAttack 攻击 buffer：0.3s 窗口，攻击段结束即生效） =====

    private void StartGuardBuffer()
    {
        guardBuffered = true;
        guardBufferedStartTime = Time.time;
        GuardProbe("格挡预输入（攻击连段中按右键）");
    }

    private void CheckGuardBufferTimeout()
    {
        if (guardBuffered && Time.time >= guardBufferedStartTime + guardBufferedDuration)
            guardBuffered = false;
    }

    /// <summary>预输入生效：攻击段结束（isAttacking 清除）即起格挡。
    /// 受击硬直中挂起不消费（等超时作废，或硬直结束、窗口未过时起手），与普攻 buffer 的 CanMove 等待同款。</summary>
    private void ApplyGuardBuffer()
    {
        if (!guardBuffered) return;
        if (attack != null && attack.IsAttacking) return;
        if (hurt != null && hurt.IsStunned) return;
        guardBuffered = false;
        TryEnterGuard();
    }

    private void EnterGuard()
    {
        isGuarding = true;
        blockStartTime = Time.time; // 首次改判窗口自按下右键起算（缩放时间）
        lastDefendTime = -999f;     // 重新起格挡 = 自动招架窗口归零
        SyncGuardLock();   // 第三把独立锁：格挡期间脚本位移/转向停，root motion 接管
        movementProvider.ResetMoveSpeed();
        UpdateStaminaRegenSlow(); // 防御期体力恢复减速
        blendMoveX = 0f; // BlendTree 从中心（守姿）起步：参数与平滑状态一并归零
        blendMoveY = 0f;
        animator.SetFloat(MoveXHash, 0f);
        animator.SetFloat(MoveYHash, 0f);
        animator.SetFloat(SpeedHash, 0f);
        // 起格挡混合 0.06s=原 0.2s 的 30%（用户定：进入格挡链路要快）；
        // 其它格挡过渡（裁决/破防/退出/自愈）仍为 0.2s 不变
        animator.CrossFade(DefensePath("APose2Defense"), 0.06f);
        // 格挡建立音：招架改判窗口（blockStartTime 起 autoParryWindow）起点的听觉提示——
        // 预输入缓冲/连段结束自动补起格挡都会静默重置窗口，没有这声玩家无法感知窗口从哪一刻开始
        var guardAudio = Script.Audio.AudioManager.Get();
        if (guardAudio != null) guardAudio.PlayGuardEstablish();
        GuardProbe("起格挡（判定即刻生效，进入动画仅表现层）");
    }

    /// <summary>
    /// 松键收格挡（用户 2026-10-15 定稿「格挡取消手感」）：
    /// 不再等受击/招架反应动画播完——当帧清反应锁（⇒ 松键即可攻击/技能/闪避/大招）并 CrossFade 回 Locomotion；
    /// 混合时长 guardExitDuration（＝举起动画时长：APose2Defense 0.4s ÷ 倍率 1.5 ≈ 0.267s）。
    /// 顺带作废未消费的格挡预输入：按了就松，不该在攻击段末又冒出守姿。
    /// </summary>
    private void ReleaseGuard()
    {
        guardBuffered = false;
        if (isReacting) StopReactionCore(); // 反应中松键：清锁并停反应协程（反应动画由下面的收格挡混合直接收掉）
        if (isGuarding) ExitGuard(true);
    }

    /// <summary>
    /// 动作起手打断收格挡混合（普攻 StartAttack 调用）。技能/大招走 animator.Play、闪避走 CrossFadeInFixedTime，
    /// 都是 API 直切、本就不受"过渡进行中不可打断"阻挡，无需调用。
    /// 根因：收格挡那次 CrossFade(guardExitDuration≈0.267s) 还在跑时，attacked 触发器要等混合播完才生效
    /// （表现＝松键瞬间按攻击没反应，格挡全放下后才"像预输入"地出刀）。
    /// 这里把收格挡混合换成 guardExitBreakFade 的极短混合，动作自己的过渡随即接管。
    /// 仍在格挡/反应/破防中（走各自既有路径）或已过收格挡窗口时不动。
    /// </summary>
    public void NotifyActionStarted()
    {
        if (animator == null) return;
        if (isGuarding || isReacting || isBroken) return;
        if (Time.time - lastGuardExitTime > guardExitDuration) return; // 不在收格挡混合窗口内
        animator.CrossFade("Locomotion", guardExitBreakFade);
    }

    /// <summary>退出格挡。fadeToLocomotion=false 时不切动画（交给闪避/受击动画接管）。</summary>
    private void ExitGuard(bool fadeToLocomotion)
    {
        if (!isGuarding) return;
        isGuarding = false;
        lastGuardExitTime = Time.time;
        SyncGuardLock();
        movementProvider.ResetMoveSpeed();
        UpdateStaminaRegenSlow(); // 离开防御：恢复倍率还原
        animator.SetFloat(SpeedHash, 0f);
        // 不归零 MoveX/MoveY：CrossFade 出 BlendTree 的混合期内混合源保持真实步态淡出，
        // 一帧归零会让源姿态瞬间跳回守姿（收步生硬）；残留值由 EnterGuard 统一归零重置
        // 收格挡时长 = guardExitDuration（＝举起动画时长；用户定：松键放下与举起等长）
        if (fadeToLocomotion) animator.CrossFade("Locomotion", guardExitDuration);
        GuardProbe("收格挡（混合 " + guardExitDuration.ToString("0.000") + "s）");
    }

    /// <summary>闪避取消格挡（PlayerDodge.StartDodge 调用）：只放锁，动画交给闪避 AnyState 出边。</summary>
    public void NotifyDodge()
    {
        if (isGuarding) ExitGuard(false);
    }

    /// <summary>
    /// 攻击打断格挡（PlayerAttack.GetLeftButton 在 StartAttack 成手后调用）：只放锁不切动画，
    /// 出动画交给 attacked 触发器（APose2Defense/Block_Locomotion → Attack01_1 过渡 0.25s）。
    /// 调用顺序=先 StartAttack 后本方法：体力预检失败未起手时保持格挡不破。
    /// </summary>
    public void NotifyAttackBreak()
    {
        if (!isGuarding) return;
        ExitGuard(false);
        GuardProbe("攻击打断格挡（→A1）");
    }

    /// <summary>
    /// 受击通知（PlayerHurtController.OnHealthChanged 调用）：格挡失败自动退格挡（hurt AnyState 零成本打断）；
    /// 破防中被打 → EnableControlPlus 兜底解锁（受击自己的硬直锁接管，缺这步 = 破防中被打永久锁死）。
    /// </summary>
    public void NotifyHurt()
    {
        StopReactionCore(); // 反应中被打：先清反应锁（不校准），再走原受击链
        if (isGuarding) ExitGuard(false);
        EnableControlPlus();
    }

    // ===== 裁决（CombatHandler.HandleHit 在 AddHurtGain/ApplyDamage 之前调用） =====

    /// <summary>
    /// 对一次命中做格挡裁决。返回非 Fail = 已防住（伤害 0，调用方跳过 AddHurtGain 与 ApplyDamage，
    /// 保留音效/卡肉/镜头晃）；返回 Fail = 走原受击链。
    /// 反应中重复触发（反应动画期间再命中，无论右键是否按住）：按当前反应类型全额重跑
    /// （重播同一反应动画 + 按档位扣体力/加战意 + 招架 BOSS 反馈）——旋风连击全招架由此而来，
    /// 即"自动招架窗口"（PlayerDefense 表 autoParryWindow，秒）：自上次成功裁决滚动计时，
    /// 命中即刷新、次数不限；窗口外的命中落到格挡成功，反应动画仍在播也改判。
    /// parryRejudgeWindow 只作首次改判窗口（本次格挡尚未成功裁决过时自起格挡计时）。
    /// fromBladeWave=true：本次命中来自 BOSS 刀气投射物——招架分支跳过 20 点削韧（反弹刀气由投射物脚本结算 50 伤害 + 70 失衡）。
    /// </summary>
    public GuardVerdict AdjudicateHit(GameObject attacker, GameObject battleAttributeObj, int damage, bool fromBladeWave = false)
    {
        if (isBroken)
        {
            GuardProbe("裁决=未防住（破防中）dmg=" + damage + (fromBladeWave ? " blade" : ""));
            return GuardVerdict.Fail; // 破防中不格挡：正常扣血走受击链
        }
        if (attacker == null) return GuardVerdict.Fail;
        if (!isGuarding && !isReacting)
        {
            GuardProbe("裁决=未防住（当前未举盾/不在反应）dmg=" + damage + (fromBladeWave ? " blade" : ""));
            return GuardVerdict.Fail; // 未格挡且不在反应中：走原受击链
        }
        if (IsAttackerBehind(attacker))
        {
            GuardProbe("裁决=未防住（背面来招）dmg=" + damage + (fromBladeWave ? " blade" : ""));
            return GuardVerdict.Fail; // 背面来招直接受击（BossDefenseController 同口径）
        }
        bool wasReacting = isReacting;

        // 招架窗口（表控，秒）：
        // - parryRejudgeWindow：首次改判窗口，本次格挡尚未成功裁决过时自起格挡计时；
        // - autoParryWindow：自动招架窗口，自上次成功裁决（招架/格挡）滚动计时，命中即刷新、次数不限。
        bool inFirstWindow = lastDefendTime < 0f && Time.time - blockStartTime <= parryRejudgeWindow;
        bool inAutoWindow = lastDefendTime > 0f && Time.time - lastDefendTime <= autoParryWindow;
        bool inParryWindow = inFirstWindow || inAutoWindow;

        // 招架：窗口内命中 → 当帧改判（体力-5/战意+20/伤害0）；格挡反应（BlockHit）中再命中 → 恒为再格挡；
        // 窗口外的命中落到格挡成功（反应动画仍在播也改判）
        bool parryBranch = wasReacting ? reactionStateName != "BlockHit" && inParryWindow
                                       : inParryWindow;
        if (parryBranch)
        {
            if (stamina == null || stamina.ConsumeStamina(parryStaminaCost))
            {
                if (will != null) will.AddWill(parryWillGain);
                ReactionStart(wasReacting ? reactionStateName
                                          : ResolveParryStateName(GetImpactTypeId(battleAttributeObj)), attacker);
                // 刀气反弹的 50 伤害 + 70 失衡由 BossBladeProjectile 结算，这里跳过 20 削韧避免双算
                if (!fromBladeWave)
                {
                    ParryFeedbackBoss(attacker, battleAttributeObj);
                    ApplyDefensePoiseDamage(attacker, parryPoiseDamage); // 招架参与打失衡（PlayerDefense 表）
                }
                if (parryVfx == null) parryVfx = GetComponent<PlayerParryVFX>(); // 懒获取缓存（特效组件可选挂载）
                if (parryVfx != null) parryVfx.OnParry(attacker); // 招架刺爆：内部 null 守卫 + try/catch，异常只丢特效不打断裁决链
                lastDefendTime = Time.time; // 自动招架窗口滚动刷新（下一刀须落在 autoParryWindow 内才续接）
                var audioParry = Script.Audio.AudioManager.Get();
                if (audioParry != null) audioParry.PlayGuardParry(); // 招架清脆金属（项目亮点的高光音）
                GuardProbe((wasReacting ? "裁决=招架（反应中重复触发）" : "裁决=招架（窗口内命中）")
                           + " 自动窗口 " + autoParryWindow.ToString("0.00") + "s");
                return GuardVerdict.Parry;
            }
            // 招架体力不足 → 落到格挡判定（必然也不足 → 破防）
        }

        // 格挡成功：体力 -= 本次实际伤害 × blockStaminaPerDamage / 战意+5 / 伤害0
        // （格挡反应期间重复命中同走这里=再格挡）。2026-10-22 用户口径：不再是固定值，
        // 按 BOSS 这一招的真实伤害扣（已含 BossSkills「伤害倍率」后的值，见 BlockStaminaCostFor）。
        float blockCost = BlockStaminaCostFor(damage);
        // blockCost<=0（0 伤害/负伤害）不走消耗：否则 ConsumeStamina(0) 返回 false，会把格挡误判成破防
        bool blockPaid = stamina == null || blockCost <= 0f || stamina.ConsumeStamina(blockCost);
        if (blockPaid)
        {
            if (will != null) will.AddWill(blockWillGain);
            ReactionStart("BlockHit", attacker);
            ApplyDefensePoiseDamage(attacker, blockPoiseDamage); // 格挡参与打失衡（PlayerDefense 表）
            if (parryVfx == null) parryVfx = GetComponent<PlayerParryVFX>(); // 懒获取缓存（与招架分支同款）
            if (parryVfx != null) parryVfx.OnBlockSparks(); // 格挡只有火花：不带刺球/十字刀光（内部 try/catch，异常只丢火花）
            lastDefendTime = Time.time; // 窗口滚动刷新（格挡成功同样重算自动招架窗口起点）
            var audioBlock = Script.Audio.AudioManager.Get();
            if (audioBlock != null) audioBlock.PlayGuardBlock(false); // 格挡金属闷响（与 BOSS 举盾同一条，原调）
            GuardProbe((wasReacting ? "裁决=格挡成功（反应中重复触发）" : "裁决=格挡成功")
                       + " 体力-" + blockCost.ToString("0.#") + "（伤害 " + damage + "×" + blockStaminaPerDamage.ToString("0.##") + "）");
            return GuardVerdict.Block;
        }

        // 破防：ConsumeStamina 预检失败（体力 < 本次伤害×系数）
        GuardProbe("裁决=破防（需要体力 " + blockCost.ToString("0.#") + "，现有 "
                   + (stamina != null ? stamina.GetCurrentStamina().ToString("0.#") : "无Stamina组件") + "）");
        StartBroken(attacker);
        var audioBroken = Script.Audio.AudioManager.Get();
        if (audioBroken != null) audioBroken.PlayGuardBlock(false, 0.82f); // 破防复用格挡金属音降调（更沉＝架势崩了）
        return GuardVerdict.Broken;
    }

    /// <summary>
    /// 格挡一次要扣的体力 = 本次来招的【实际伤害】× blockStaminaPerDamage（PlayerDefense 表）。
    /// “实际伤害”就是 CombatHandler 传进 AdjudicateHit 的 damage——它由 HitboxController 在命中瞬间
    /// 读 BattleAttributes.GetDamage() 得到，已经算过 BOSS 招式伤害倍率（BossSkills「伤害倍率」），
    /// 所以蓄力下砸（×2）扣的是放大后的量，普通招式扣普通量。
    /// 负伤害（治疗/异常数据）按 0 处理；系数 0 = 格挡不耗体力。
    /// </summary>
    private float BlockStaminaCostFor(int damage)
    {
        return Mathf.Max(0f, damage) * Mathf.Max(0f, blockStaminaPerDamage);
    }

    /// <summary>
    /// 防御成功（招架/格挡）对攻击者附加削韧：让防御手段也参与"打失衡"（PlayerDefense 表 parryPoiseDamage/blockPoiseDamage）。
    /// 攻击者身上没有 Poise（非 BOSS）时静默跳过；失衡触发/计数由 Poise 自己处理，此处不做任何额外记账。
    /// </summary>
    private void ApplyDefensePoiseDamage(GameObject attacker, float amount)
    {
        if (attacker == null || amount <= 0f) return;
        var poise = attacker.GetComponentInChildren<Script.Base.BattleAttribute.Poise>();
        if (poise != null) poise.AddPoiseDamage(amount);
    }

    /// <summary>是否背面来招（攻击者在玩家身后 180°）：BossDefenseController.IsPlayerBehindBoss 同口径。</summary>
    private bool IsAttackerBehind(GameObject attacker)
    {
        Vector3 toAttacker = attacker.transform.position - transform.position;
        toAttacker.y = 0f;
        if (toAttacker.sqrMagnitude < 0.0001f) return false;
        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        fwd.Normalize();
        return Vector3.Dot(fwd, toAttacker.normalized) < 0f;
    }

    /// <summary>
    /// 招架对 BOSS 的反馈：复用 InterruptForHit（冲击力档位 → 受顿/失衡 = 玩家追击窗口），零新增 BOSS 系统。
    /// impact 取来招自身的冲击力（BOSS 招式反震）：轻招不足强韧度不顿，重招招架即追击窗口。
    /// </summary>
    private void ParryFeedbackBoss(GameObject attacker, GameObject battleAttributeObj)
    {
        var bossAI = attacker.GetComponent<BossAIController>();
        if (bossAI == null) bossAI = attacker.GetComponentInChildren<BossAIController>();
        if (bossAI == null) return;
        float impact = 0f;
        if (battleAttributeObj != null)
        {
            var ba = battleAttributeObj.GetComponent<Script.Base.BattleAttribute.BattleAttributes>();
            if (ba != null) impact = ba.GetAttackImpact();
        }
        bossAI.InterruptForHit(transform.position, impact);
    }

    // ===== 反应动画（BlockHit/Parry*）：开始即 DisableControl+，结束解锁，重复触发全额重跑 =====

    /// <summary>
    /// 重算格挡锁（单源重算，防破防/反应两把锁交接互踩）：
    /// 格挡/破防/反应任一激活即锁脚本位移（root motion 或硬直接管）。
    /// 所有锁标志（isGuarding/isBroken/isReacting）变化后统一调它，替代成对 SetGuardLock(true/false)。
    /// </summary>
    private void SyncGuardLock()
    {
        if (movementProvider == null) return;
        movementProvider.SetGuardLock(isGuarding || isBroken || isReacting || isRollLocked);
    }

    /// <summary>
    /// 启动反应动画（首次 CrossFade 0.2s；反应中重复 Play 全路径 0 帧硬重启——
    /// CrossFade 到正在播的同一状态不会重播，Play 带 normalizedTime 0 才会，先例=PlayerSkill.TrySkill）。
    /// 同时：上 isReacting 锁（DisableControl+）+ 朝向 Y 平面直贴攻击者
    /// （高频命中容不得 10/s 慢转，且转身被反应动作掩盖）。
    /// </summary>
    private void ReactionStart(string stateName, GameObject attacker)
    {
        reactionStateName = stateName;

        // 直贴攻击者 + 记录位置（反应结束校准兜底用）
        if (attacker != null)
        {
            lastAttacker = attacker.transform.position;
            Vector3 dir = lastAttacker - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude > 0.0001f)
                transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
        }

        bool repeat = isReacting; // 进入前已在反应中 = 重复触发
        // 45f 提前解锁后再招架（isReacting 已清但同状态仍在播/退出淡出中）同样要硬重启：
        // CrossFade 到正在播的同一状态不会重播（先例=PlayerSkill.TrySkill），不重启会断动画且协程空等 0.5s 超时
        var curState = animator.GetCurrentAnimatorStateInfo(0);
        bool restartSameState = repeat || curState.shortNameHash == Animator.StringToHash(stateName);
        isReacting = true;
        SyncGuardLock();
        UpdateStaminaRegenSlow();

        if (restartSameState)
        {
            animator.Play(DefensePath(stateName), 0, 0f);
            reactionCount++;
            GuardProbe((repeat ? "反应重复触发（第 " + reactionCount + " 次）" : "同状态硬重启（45f解锁后再招架）") + "：" + stateName);
        }
        else
        {
            animator.CrossFade(DefensePath(stateName), 0.2f);
            reactionCount = 0;
            GuardProbe("反应开始：" + stateName);
        }

        // 同状态重启检测：记录旧 nt 供协程判定"重启生效"（状态机未更新前仍报旧 nt，可能已>1 误判播完）
        float startNt = 0f;
        var cur = animator.GetCurrentAnimatorStateInfo(0);
        if (cur.shortNameHash == Animator.StringToHash(stateName)) startNt = cur.normalizedTime;

        if (reactionRoutine != null) StopCoroutine(reactionRoutine);
        reactionRoutine = StartCoroutine(ReactionRoutine(stateName, startNt));
    }

    /// <summary>
    /// 反应动画编排（仿 BrokenRoutine：normalizedTime 驱动 + safetyCap 墙钟兜底，卡肉/攻速免疫）：
    /// 入态等待 → nt>=1 或状态被接走（受击/破防/出边回 Block_Locomotion）→ FinishReaction 清锁（幂等）。
    /// startNt>0 = 同状态 Play 硬重启：以"nt 回落到启动值之下"为重启生效信号。
    /// </summary>
    private System.Collections.IEnumerator ReactionRoutine(string stateName, float startNt)
    {
        const float safetyCap = 6f;
        float safety = 0f;
        int targetHash = Animator.StringToHash(stateName);

        while (animator == null || animator.GetCurrentAnimatorStateInfo(0).shortNameHash != targetHash)
        {
            if (safety > 0.5f) { FinishReaction(); yield break; }
            safety += Time.deltaTime;
            yield return null;
        }

        if (startNt > 0f)
        {
            while (true)
            {
                var st0 = animator.GetCurrentAnimatorStateInfo(0);
                if (st0.shortNameHash != targetHash) break;
                if (st0.normalizedTime < startNt) break; // 重启生效（nt 回落）
                if (safety > 0.5f) { FinishReaction(); yield break; }
                safety += Time.deltaTime;
                yield return null;
            }
        }

        while (true)
        {
            var st = animator.GetCurrentAnimatorStateInfo(0);
            if (st.shortNameHash != targetHash) break; // 被接走：中止也走 FinishReaction 清锁
            float nt = st.normalizedTime;
            if (nt >= 1f) break; // 播完（出边 exit-time 0.95 会先启动回 Block_Locomotion 的过渡，此处兜底）
            safety += Time.deltaTime;
            if (safety > safetyCap) break;
            yield return null;
        }
        FinishReaction();
    }

    /// <summary>清反应锁（幂等）：停协程 + isReacting=false + 统一重算锁与恢复倍率。
    /// 打断路径（NotifyHurt/StartBroken）与正常结束（FinishReaction）共用，任何路径不得泄漏锁。</summary>
    private void StopReactionCore()
    {
        if (reactionRoutine != null) { StopCoroutine(reactionRoutine); reactionRoutine = null; }
        if (!isReacting) return;
        isReacting = false;
        reactionCount = 0;
        SyncGuardLock();
        UpdateStaminaRegenSlow();
    }

    /// <summary>
    /// 反应正常结束（播完/出边回守姿/兜底）：清锁 + 敌向校准一次（防高频连击中 BOSS 绕背、
    /// 下一刀自动招架因背面判定失败）。右键仍按住无需切动画（出边自动回 Block_Locomotion）；
    /// 松键则当帧走 ReleaseGuard：不等反应播完，反应动画被收格挡混合直接收掉（收格挡期已解锁，本方法不再被走到）。
    /// </summary>
    private void FinishReaction()
    {
        StopReactionCore();

        // 敌向校准：锁定→目标（锚点归一到 BOSS 根，照 PlayerSkill.AimSkill 写法）；未锁定→最近命中攻击者
        if (targetingSystem != null && targetingSystem.HasTarget && targetingSystem.CurrentTarget != null)
        {
            var ai = targetingSystem.CurrentTarget.GetComponentInParent<BossAIController>();
            Transform anchorT = ai != null ? ai.transform : targetingSystem.CurrentTarget.root;
            Vector3 dir = anchorT.position - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
                GuardProbe("反应结束·敌向校准（锁定目标 " + anchorT.name + "）");
            }
        }
        else if (lastAttacker.sqrMagnitude > 0.0001f)
        {
            Vector3 dir = lastAttacker - transform.position;
            dir.y = 0f;
            if (dir.sqrMagnitude > 0.0001f)
            {
                transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
                GuardProbe("反应结束·敌向校准（未锁定，lastAttacker）");
            }
        }
    }

    /// <summary>
    /// 招架动画 45f 动画事件挂点（Parry01/Parry03 两支 clip 各挂一个）：
    /// 反应提前收尾——清反应锁（=解除反应期 DisableControl+，恢复行动可接反击/闪避）+ 敌向校准，
    /// 动画继续播完由 0.95 出边回 Block_Locomotion。解锁后再命中走 0.3s 改判窗口（内=再招架，
    /// ReactionStart 同状态 Play 硬重启重播动画；外=格挡成功）。幂等，与协程正常收尾共用 FinishReaction。
    /// 已松键收格挡时（isGuarding/isReacting 双 false，动画正在收格挡混合中）直接返回：
    /// 锁早已清、也没必要再强行校准敌向（松键后玩家已可自由转向，那一刻的 LookRotation 会变成"回头一帧"）。
    /// </summary>
    public void FinishParryReaction()
    {
        if (!isGuarding && !isReacting) return;
        FinishReaction();
    }


    // ===== 破防（DisableControl+ / EnableControl+ 成对 API，单锁单释） =====

    /// <summary>
    /// 破防：挂 DisableControl+（脚本持锁，强于 clip 动画事件：含闪避）+ 播 Broken + 脚本击退。
    /// 锁随 Broken 动画存续——时长完全由动画决定（guardBreakAnimSpeed 唯一调参），不引入第二个时间参数。
    /// </summary>
    private void StartBroken(GameObject attacker)
    {
        StopReactionCore(); // 反应中体力打穿破防：先清反应锁，再挂破防锁（防双锁叠加）
        DisableControlPlus();
        isGuarding = false; // 破防期间不再格挡：命中正常扣血（破防不是无敌）
        SyncGuardLock(); // isGuarding 退出也走统一重算（isBroken 持锁，不互踩）

        animator.SetFloat(GuardBreakSpeedHash, guardBreakAnimSpeed);
        animator.SetFloat(MoveXHash, 0f);
        animator.SetFloat(MoveYHash, 0f);
        animator.CrossFade(DefensePath("GuardBroken"), 0.2f);

        // 脚本击退：方向恒为背向攻击者（破防瞬间固定）
        knockbackDir = Vector3.zero;
        if (attacker != null)
        {
            Vector3 d = transform.position - attacker.transform.position;
            d.y = 0f;
            if (d.sqrMagnitude > 0.0001f) knockbackDir = d.normalized;
        }
        if (brokenRoutine != null) StopCoroutine(brokenRoutine);
        brokenRoutine = StartCoroutine(BrokenRoutine());
        GuardProbe("裁决=破防（DisableControl+ 挂锁 + 脚本击退 " + guardKnockbackDistance.ToString("0.00") + "m）");
    }

    /// <summary>DisableControl+：禁移动（格挡锁）/攻击/技能/大招/闪避（各组件入口读 IsControlLocked）。</summary>
    public void DisableControlPlus()
    {
        if (isBroken) return;
        isBroken = true;
        SyncGuardLock();
        UpdateStaminaRegenSlow(); // 破防仍属防御态：恢复减速延续
    }

    /// <summary>EnableControl+：解锁（幂等——正常 Broken 播完与受击链兜底两路都走它，单锁单释防双锁叠加）。</summary>
    public void EnableControlPlus()
    {
        if (!isBroken) return;
        isBroken = false;
        SyncGuardLock();
        UpdateStaminaRegenSlow(); // 若仍在格挡（重回）会由 EnterGuard 再压低，这里按当前态归位
        GuardProbe("EnableControl+ 解锁");
    }

    /// <summary>
    /// 防御期体力恢复减速：格挡或破防期间 Stamina 恢复倍率 = blockStaminaRegenRate/100，其余时刻 1。
    /// 所有防御状态进出口（EnterGuard/ExitGuard/DisableControlPlus/EnableControlPlus）统一走这里，防漏还原。
    /// </summary>
    private void UpdateStaminaRegenSlow()
    {
        if (stamina == null) return;
        stamina.SetRegenMultiplier((isGuarding || isBroken || isReacting) ? blockStaminaRegenRate / 100f : 1f);
    }

    /// <summary>
    /// 破防编排（normalizedTime 驱动——不用固定秒数，卡肉/攻速偏移天然免疫）：
    /// 击退进度=normalizedTime（快出慢收），时长随 guardBreakAnimSpeed 同比例缩放；
    /// 被 AnyState 受击接走（状态切走）→ 直接结束，解锁由受击链路 NotifyHurt→EnableControlPlus 负责。
    /// </summary>
    private System.Collections.IEnumerator BrokenRoutine()
    {
        const float safetyCap = 6f; // 墙钟兜底（正常 1.833s/速度 + 卡肉停顿）
        float safety = 0f;

        while (animator == null || animator.GetCurrentAnimatorStateInfo(0).shortNameHash != GuardBrokenHash)
        {
            if (safety > 0.5f) { FinishBroken(); yield break; }
            safety += Time.deltaTime;
            yield return null;
        }

        float lastK = 0f;
        while (true)
        {
            var st = animator.GetCurrentAnimatorStateInfo(0);
            if (st.shortNameHash != GuardBrokenHash) yield break; // 受击/死亡接管：不收尾不切动画
            float nt = st.normalizedTime;

            if (characterController != null && knockbackDir.sqrMagnitude > 0.0001f)
            {
                float k = BrokenKnockCurve(Mathf.Clamp01(nt));
                float moved = (k - lastK) * guardKnockbackDistance;
                if (moved > 0.00001f) characterController.Move(knockbackDir * moved);
                lastK = k;
            }

            if (nt >= 1f) break;
            safety += Time.deltaTime;
            if (safety > safetyCap) break;
            yield return null;
        }
        FinishBroken();
    }

    /// <summary>快出慢收曲线（ease-out cubic）。</summary>
    private static float BrokenKnockCurve(float t) => 1f - Mathf.Pow(1f - t, 3f);

    private void FinishBroken()
    {
        brokenRoutine = null;
        EnableControlPlus();
        var mouse = Mouse.current;
        if (mouse != null && mouse.rightButton.isPressed)
        {
            EnterGuard(); // Broken 播完右键仍按住 → 自动重回格挡（窗口重新起算）
        }
        else
        {
            // GuardBroken 无出边：脚本切回 Locomotion（末态≈剑垂待机，CrossFade 顺滑）
            lastGuardExitTime = Time.time;
            movementProvider.ResetMoveSpeed();
            animator.SetFloat(SpeedHash, 0f);
            animator.CrossFade("Locomotion", 0.2f);
        }
    }

    // ===== 格挡期间每帧：朝向 + BlendTree 参数 =====

    private void TickGuardFrame()
    {
        if (animator == null) return;

        // 移动向量（相机系世界方向，来自 PlayerMove 原始输入）
        Vector2 input = playerMove != null ? playerMove.GetRawInput() : Vector2.zero;
        Vector3 camFwd = Vector3.forward, camRight = Vector3.right;
        var cam = playerMove != null ? playerMove.CameraTransform : null;
        if (cam != null)
        {
            camFwd = cam.forward; camFwd.y = 0f; camFwd.Normalize();
            camRight = cam.right; camRight.y = 0f; camRight.Normalize();
        }
        Vector3 moveDir = camFwd * input.y + camRight * input.x;
        if (moveDir.sqrMagnitude > 1f) moveDir.Normalize();

        bool locked = targetingSystem != null && targetingSystem.HasTarget && targetingSystem.CurrentTarget != null;
        float mx = 0f, my = 0f;
        if (moveDir.sqrMagnitude > 0.0001f)
        {
            Vector3 fwd;
            if (locked)
            {
                // BlendTree 参数分解系：锁定 → BOSS 相对系（CurrentTarget 方向为 forward）
                fwd = targetingSystem.CurrentTarget.position - transform.position;
                fwd.y = 0f;
                fwd = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : transform.forward;
            }
            else
            {
                // 未锁定：与正常移动完全同款——身体转向相机系移动方向（PlayerRotate 同速同参），
                // BlendTree 参数按身体系分解（Walk 动画根位移是身体相对方向），
                // 移动方向=输入方向，转头只改变"该往哪转"，不再造成方向错乱
                fwd = transform.forward;
                fwd.y = 0f;
                fwd = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;
                var moveRotation = Quaternion.LookRotation(moveDir.normalized, Vector3.up);
                float rotateSpeed = movementProvider != null ? movementProvider.GetRotateSpeed() : 5f;
                transform.rotation = Quaternion.Slerp(transform.rotation, moveRotation, rotateSpeed * Time.deltaTime);
            }
            Vector3 right = Vector3.Cross(Vector3.up, fwd);
            mx = Vector3.Dot(moveDir, right);
            my = Vector3.Dot(moveDir, fwd);
        }

        // BlendTree 参数平滑：待机(中心 Loop)↔移动(外圈 Walk) 权重渐变。参数一帧跳变是
        // "起步/收步生硬"的根源——正常移动侧由 PlayerMove 的 Speed Lerp 承担同款平滑，
        // 格挡侧此前按键即满值所以生硬；卡肉冻结期间本方法不跑（Update 早退），天然停摆。
        float blendAlpha = Mathf.Clamp01(guardBlendSmooth * Time.deltaTime);
        blendMoveX = Mathf.Lerp(blendMoveX, mx, blendAlpha);
        blendMoveY = Mathf.Lerp(blendMoveY, my, blendAlpha);
        animator.SetFloat(MoveXHash, blendMoveX);
        animator.SetFloat(MoveYHash, blendMoveY);

        // 锁定时朝向强制对 BOSS（防御动画旋转已烘焙 LoopBlendOrientation=1，不冲突）
        if (locked)
        {
            Vector3 fwd = targetingSystem.CurrentTarget.position - transform.position;
            fwd.y = 0f;
            if (fwd.sqrMagnitude > 0.0001f)
            {
                var targetRotation = Quaternion.LookRotation(fwd.normalized, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, guardRotateSpeed * Time.deltaTime);
            }
        }
    }

    /// <summary>格挡链路探针：写项目根 ProbeLogs/guard_log.txt（用户验证用）。</summary>
    private void GuardProbe(string msg)
    {
        try
        {
            string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
            string dir = System.IO.Path.Combine(root, "ProbeLogs");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, "guard_log.txt");
            System.IO.File.AppendAllText(path, "t=" + Time.time.ToString("0.000") + " " + msg + System.Environment.NewLine);
        }
        catch (System.Exception) { }
    }
}
