using UnityEngine;

/// <summary>
/// 玩家技能（E 键）——突刺：三层充能（开局 1 层，每 skillCooldown 秒回 1 层），
/// 消耗 1 层施放 SPAttack02 突刺，伤害=skillDamage（绝对值），削韧 skillPoise，冲击力 skillImpact。
/// 控制流与普攻同款动画事件（clip 上排 DisableControl/EnableHitbox/DisableHitbox/EnableControl）：
/// 起手锁操控、事件位开关伤害碰撞箱；EnableHitbox 在 KatanaAnimationEvents 里走突刺分支；
/// **154f 之前强制控制**（不可被攻击/动画/输入打断），**154f EnableControl 事件位恢复行动**；
/// 154f 前的重复 E 走预输入缓存，154f 解锁后再接；解锁不等于动画强切，尾巴按正常行动处理。
/// 结构：控制器上 Skill 拆成两段前后相连——SkillWindup（前摇 0~100f，副本裁剪段，
/// m_Speed=2 加速唯一调参）与 Skill（100f 起主段：原片段原事件原出边，状态名不动保 SkillHash 语义）；
/// 前摇段播完走 exit-time 过渡接主段，TransitionOffset=100f/整段长 跳过主段前 100f，
/// AimSkill/伤害窗/解锁事件全在主段按整段归一化时刻照常触发，协程事件窗扫描也延后到进主段才做。
/// 前冲位移由协程在伤害窗（=EnableHitbox→DisableHitbox 事件位）内匀速推完 skillDashDistance。
/// ⚠ 位移只认这条前冲：PlayerDodge.OnAnimatorMove 在突刺期间**不应用 clip 根运动**（它一定义
/// OnAnimatorMove，Unity 就不再自动应用根运动，全部状态由它接管）。2026-10-15 实测：未豁免时
/// SPAttack02 的根运动会在前摇白推 3.87m、伤害窗内再叠 1.17m，整段 12.4m——"贴着 BOSS 按 E 飞出去"。
/// 突刺停位（两条保险）：伤害窗首帧把「方向锁到 BOSS + 总距离夹到 到BOSS距离 + skillStopBehindBoss」，
/// 窗内再用 GuardPassThrough 反应式兜底 ⇒ 穿过去就停在 BOSS 身后该距离；够不着也只朝 BOSS 靠近、不会更远。
/// ⚠ 方向也必须锁：AimSkill 在 nt≈0.329 才定向、伤害窗 nt≈0.415 才开，首帧朝向可能是转向前的旧朝向，
/// 瞄准：动画进行到 104f 空事件（functionName=AimSkill）瞬间才定向，TrySkill 施放时不瞄——
/// 锁定目标无条件转头；未锁定时锥角+半径内软吸附。大招演出期间禁止施放。
/// 时序模型：不用固定秒数等待——战意凌然攻速（animator.speed&gt;1）与卡肉冻结（animator.speed=0）
/// 都会让实际动画时长偏离固定秒数，normalizedTime 只随动画推进，天然免疫这两者。
/// 战意口径（2026-10-22 用户定稿）：命中 +skillWillGain（基础 10）；
/// 若命中瞬间 BOSS 正在攻击动作中、**或**正举盾被这一击打断（破防＝打断 BOSS 攻击的特例），
/// 本次战意 ×skillCounterWillMul（1.5）、伤害 ×skillCounterDamageMul（1.5）、削韧 ×skillCounterPoiseMul（1.5）。
/// 破防**不再**额外给第二份战意（BattleWill.gainPerBreak / AddBreakGain 保持不接线）。
/// </summary>
public class PlayerSkill : MonoBehaviour
{
    [Header("突刺技能（E 键，三层充能）")]
    [Tooltip("突刺伤害（绝对值，PlayerSkill 表 skillDamage 配置）")]
    [SerializeField] private float skillDamage = 10f;
    [Tooltip("突刺命中附加失衡值（PlayerSkill 表 skillPoise 配置）")]
    [SerializeField] private float skillPoise = 30f;
    [Tooltip("突刺命中战意获取（PlayerSkill 表 skillWillGain 配置，基础 10）：" +
             "每次命中都给；命中时 BOSS 正在攻击动作中、或正举盾被这一击打断（破防），" +
             "算「攻击时打断」⇒ 本次战意再 ×skillCounterWillMul（表值 1.5）。" +
             "破防不再额外给第二份战意（BattleWill.gainPerBreak 未接线）")]
    [SerializeField] private float skillWillGain = 10f;
    [Tooltip("突刺冲击力（打断判定：大于 BOSS 强韧度即打断受击，PlayerSkill 表 skillImpact 配置）")]
    [SerializeField] private float skillImpact = 3f;
    [Tooltip("反制加成：命中「攻击动作中」的 BOSS 时伤害倍率（PlayerSkill 表 skillCounterDamageMul 配置）。" +
             "打断 BOSS 防御（举盾被这一击破掉）算攻击时打断的特例 ⇒ 同样吃本倍率")]
    [SerializeField] private float skillCounterDamageMul = 1.5f;
    [Tooltip("反制加成：削韧倍率（PlayerSkill 表 skillCounterPoiseMul 配置）")]
    [SerializeField] private float skillCounterPoiseMul = 1.5f;
    [Tooltip("反制加成：战意倍率（PlayerSkill 表 skillCounterWillMul 配置，1.5 = 基础 10 → 15）。" +
             "判定同上：攻击动作中命中，或打断 BOSS 防御（破防）")]
    [SerializeField] private float skillCounterWillMul = 1.5f;
    [Tooltip("每层充能时长（秒，PlayerSkill 表 skillCooldown 配置）")]
    [SerializeField] private float skillCooldown = 7f;
    [Tooltip("最大存层数（PlayerSkill 表 skillMaxCharges 配置）")]
    [SerializeField] private int skillMaxCharges = 3;
    [Tooltip("突刺前冲总距离（米，PlayerSkill 表 skillDashDistance 配置）：伤害窗口内匀速推完，位移与动画窗口同节奏")]
    [SerializeField] private float skillDashDistance = 4.5f;
    [Tooltip("施放时自动瞄准锥角（度，PlayerSkill 表 skillAimAngle 配置）：锥角内有敌人则 AimSkill 把朝向吸到最近目标。" +
             "注意：突刺的**前冲方向**在伤害窗首帧无条件锁定最近的 BOSS（见 BeginSkillDash），与本锥角无关——本锥角只决定 AimSkill 那一下的转向/软吸附")]
    [SerializeField] private float skillAimAngle = 25f;
    [Tooltip("瞄准吸附索敌半径（米，PlayerSkill 表 skillAimRange 配置）")]
    [SerializeField] private float skillAimRange = 12f;
    [Tooltip("突刺穿过 BOSS 后停在 BOSS 身后多少米（PlayerSkill 表 skillStopBehindBoss 配置；以 BOSS 根为基准）：" +
             "前冲总距离足够（skillDashDistance ≥ 到 BOSS 距离 + 本值）才穿体并停在身后该距离；" +
             "不够则停在 BOSS 前方安全间距外，绝不进身体。2 = 用户 2026-10-23 口径")]
    [SerializeField] private float skillStopBehindBoss = 2f;
    [Tooltip("「突刺已穿过 BOSS」的横向容差（米，PlayerSkill 表 skillPassLateralRadius 配置）：" +
             "伤害窗内逐帧量玩家相对「起点→BOSS」轴的横向偏差 ≤ 本值、且越过 BOSS 到身后 skillStopBehindBoss 米，" +
             "就停冲并钉位。突刺方向已锁 BOSS ⇒ 正常偏差≈0；本值只在 BOSS 中途横向闪开时起「不误判」的过滤作用")]
    [SerializeField] private float skillPassLateralRadius = 1.2f;

    [Header("突刺穿体（防止突刺卡在 BOSS 身体里）")]
    [Tooltip("突刺穿体开关（默认开，场景 Player→PlayerSkill 可调）：伤害窗内临时解耦玩家 CC 与 BOSS 的碰撞" +
             "（关玩家 CharacterBlocker + 关 BOSS 的 BlockerCapsule + IgnoreCollision），突刺收尾原样还原。" +
             "为什么必须有它：BOSS 的 BlockerCapsule 实体胶囊（世界半径 0.42m）会物理挡住 CharacterController，" +
             "前冲在「贴身 0.72m」就被拦死，GuardPassThrough 的钉位（身后 skillStopBehindBoss 米）永远触发不了 ⇒ " +
             "玩家停在 BOSS 身体里，BOSS 一走位玩家到 BOSS 的朝向就乱转，普攻连段每段朝向乱跳（2026-10-22 排查结论）")]
    [SerializeField] private bool skillPassThroughBody = true;
    [Tooltip("突刺收尾时玩家到 BOSS 范围（最大实体碰撞体表面）的最小间距（米）：收尾先做「分离」，" +
             "仍在身体里就把玩家沿 BOSS→玩家方向推到这个间距，然后才恢复碰撞——" +
             "顺序反了会被 CC 去穿透顶飞/顶穿。落在钉位上时该值不生效（那时已在身后 skillStopBehindBoss 米）")]
    [SerializeField] private float skillMinBodyGap = 0.1f;
    [Tooltip("调试：输出突刺穿体的解耦/还原/分离日志")]
    [SerializeField] private bool debugBodyLog = false;

    [Header("突刺附魔借用（200% 档）")]
    [Tooltip("武器附魔控制器（战意 100%/200% 档）。留空则自动在玩家层级里找【非 alwaysOn】的那一套——" +
             "场景里有两套实例：一套 alwaysOn=1 常开、一套挂在武器 SlashSocket 上，必须挑后者")]
    [SerializeField] private WeaponEnchantVFXController weaponEnchant;

    [Tooltip("附魔最长持有时间（秒）：动画卡死的兜底还档（正常突刺整套约 2.6s，留余量）")]
    [SerializeField] private float enchantMaxHold = 6f;

    [Tooltip("调试：输出突刺附魔「挂上/还档」的日志（核对开关时机用）")]
    [SerializeField] private bool debugEnchantLog = false;

    [Header("突刺预输入")]
    [Tooltip("突刺演出期间再次按 E 会缓存，完整播完后自动接下一发；不会打断当前突刺")]
    [SerializeField] private bool enableSkillBuffer = true;
    private bool skillBuffered;

    /// <summary>突刺附魔当前是否挂着（按下技能立刻置 true，动画整套播完后置 false）。</summary>
    private bool enchantHeld;
    /// <summary>本次挂上附魔的时刻（watchdog 用）。</summary>
    private float enchantHeldSince;

    private int skillStored;      // 已充满的层数
    private float skillCharge;    // 当前充能进度 0~1
    private bool isSkill;

    private Animator animator;
    private IMovementProvider movementProvider;
    private Script.Base.BattleAttribute.BattleAttributes battleAttributes;
    private PlayerAttack attack;          // 取 A4 段伤害基准 + 攻击状态标记
    private PlayerUltimateSkill ultimate; // 大招演出期间禁止施放
    private PlayerDodge playerDodge;      // 闪避中禁止施放（会掐断闪避动画，OnDodgeEnd 不再触发 → isDodging 卡死）
    private PlayerHurtController hurt;    // 受击硬直中禁止施放（会掐断受击动画）
    private PlayerGuardController guard;  // 格挡/破防互斥：格挡中与 DisableControl+ 持锁中禁止施放
    private TargetingSystem targetingSystem; // 锁定目标 → 瞄准无条件吸附
    private Script.Base.Hitbox.HitboxController skillHitbox;
    private Coroutine skillRoutine;
    private Coroutine rootMotionRestoreRoutine;
    private float lastDashK; // 上帧前冲进度（0~1），增量×总距离=本帧位移
    private Vector3 skillDashStartPos; // 本次前冲起点（伤害窗首帧锁定，算 BOSS 投影用）
    private Vector3 skillDashDir;      // 本次前冲方向（伤害窗首帧锁定的水平朝前）
    private float skillDashTotal;      // 本次前冲总距离：默认 skillDashDistance，判定会穿体时夹短
    private float skillDashApplied;    // 本次已推进距离（位移量 = dashK×总距离 − 已推进）
    private Transform skillPassBoss;   // 本次前冲会穿过的 BOSS 锚点（伤害窗首帧锁定，与朝向无关）
    private Vector3 skillPassEntryDir; // 从 BOSS 指向“突刺起点”的水平单位向量（= 玩家在 BOSS 的哪一侧）
    private bool skillPassArmed;       // 穿体监控已武装（伤害窗首帧）
    private bool skillPassHalted;      // 已判定穿过：本帧起停冲（只等技能收尾）
    private CharacterController characterController;
    /// <summary>动画事件位收尾已执行（防协程兜底路径二次收尾的重复 CrossFade）。</summary>
    private bool skillFinished;

    // ===== 突刺穿体（2026-10-22：修「突刺卡在 BOSS 的 CC 里」）=====
    /// <summary>本次突刺已解耦玩家 CC × BOSS 碰撞（还原时据此判断，幂等）。</summary>
    private bool bodyDecoupled;
    /// <summary>解耦前玩家 CharacterBlocker 的启用状态（原样还原，不写死 true）。</summary>
    private bool bodyDecoupledBlockerPrev = true;
    /// <summary>解耦期间被临时关掉的 BOSS BlockerCapsule 节点。</summary>
    private readonly System.Collections.Generic.List<GameObject> bodyHiddenCapsules = new System.Collections.Generic.List<GameObject>();
    /// <summary>解耦期间被 IgnoreCollision 的 BOSS 碰撞体。</summary>
    private readonly System.Collections.Generic.List<Collider> bodyIgnoredPairs = new System.Collections.Generic.List<Collider>();
    /// <summary>解耦针对的 BOSS 锚点（分离/还原用）。</summary>
    private Transform bodyDecoupleBoss;
    /// <summary>解耦期间被临时关掉的玩家 BlockerCapsule（玩家自己的实体阻挡胶囊也要关，否则 BOSS 的 CC 会踩上去被顶起来）。</summary>
    private readonly System.Collections.Generic.List<GameObject> bodyHiddenPlayerCapsules = new System.Collections.Generic.List<GameObject>();
    /// <summary>本次突刺的距离是否够穿到 BOSS 身后（skillStopBehindBoss 米）。不够则停在前方，绝不进身体。</summary>
    private bool skillCanPass;
    /// <summary>玩家 CC 表面与 BOSS 碰撞体表面之间的安全间距（不穿体时停在前方 / 收尾分离都按它算）。</summary>
    private float skillBodyClearance = 0.8f;

    private static readonly int SkillHash = Animator.StringToHash("Skill");        // 主段（100f 起：全部事件与三条条件出边都在这段）
    private static readonly int WindupHash = Animator.StringToHash("SkillWindup"); // 前摇段（0~100f 副本裁剪，控制器上 m_Speed=2 加速）
    private static readonly int speedHash = Animator.StringToHash("Speed");

    /// <summary>突刺演出中（命中削韧强化判定用）。</summary>
    public bool IsSkillActive => isSkill;
    /// <summary>突刺削韧值（CombatHandler 读取分档用）。</summary>
    public float skillPoiseDamage => skillPoise;
    /// <summary>突刺战意获取（CombatHandler 命中结算用）。</summary>
    public float SkillWillGain => skillWillGain;
    /// <summary>反制伤害倍率（命中攻击动作中的 BOSS）。</summary>
    public float SkillCounterDamageMul => skillCounterDamageMul;
    /// <summary>反制削韧倍率。</summary>
    public float SkillCounterPoiseMul => skillCounterPoiseMul;
    /// <summary>反制战意倍率。</summary>
    public float SkillCounterWillMul => skillCounterWillMul;
    /// <summary>UI：已存层数。</summary>
    public int SkillStored => skillStored;
    /// <summary>UI：当前充能进度 0~1（存满时为 1）。</summary>
    public float SkillChargeProgress => skillStored >= skillMaxCharges ? 1f : skillCharge;
    /// <summary>UI：最大层数。</summary>
    public int SkillMaxCharges => skillMaxCharges;

    void Start()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        characterController = GetComponent<CharacterController>();
        battleAttributes = GetComponentInChildren<Script.Base.BattleAttribute.BattleAttributes>(true);
        attack = GetComponent<PlayerAttack>();
        ultimate = GetComponent<PlayerUltimateSkill>();
        playerDodge = GetComponent<PlayerDodge>();
        hurt = GetComponent<PlayerHurtController>();
        guard = GetComponent<PlayerGuardController>();
        targetingSystem = GetComponent<TargetingSystem>();
        skillStored = 1; // 开局自带 1 层，让玩家尽早接触突刺
    }

    void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        UpdateSkillCharges();
        // 开始/结算界面：清掉跨场景残留的预输入，避免下一局自动放突刺
        if (!GameFlowController.GameplayInputAllowed)
        {
            skillBuffered = false;
            return;
        }
        // 首尾流程闸门：开始界面 / 结算界面禁止施放（GameFlow 未创建时默认 true，行为不变）
        if (GameFlowController.GameplayInputAllowed
            && UnityEngine.InputSystem.Keyboard.current != null
            && UnityEngine.InputSystem.Keyboard.current.eKey.wasPressedThisFrame)
        {
            TrySkill();
        }
        // 预输入消费：上一发完整结束后的下一帧才接下一发（不在 Finalize 同帧抢动画）
        else if (skillBuffered && !isSkill)
        {
            skillBuffered = false;
            if (skillStored >= 1) TrySkill();
        }
    }

    /// <summary>
    /// 突刺期间每帧强制 Speed=0：Skill 状态有一条 `Speed > 0.1 → Locomotion` 的无 exitTime 出边，
    /// 任何移动残留/脚本时序都会让突刺在起手瞬间被切回待机；这里做最后一道硬保险。
    /// </summary>
    private void LateUpdate()
    {
        if (!isSkill || animator == null) return;
        animator.SetFloat(speedHash, 0f);
    }

    /// <summary>
    /// 突刺技能（E 键）：消耗 1 层充能，播 SPAttack02 突刺（自带 root motion 前冲），
    /// 伤害窗口按动画 normalizedTime 驱动（clip 30%~60%），伤害=skillDamage（绝对值），削韧 skillPoise。
    /// </summary>
    public void TrySkill()
    {
        if (ultimate != null && ultimate.IsUltimateActive) return;
        // 突刺演出期间：所有再次按 E 只进预输入，不改当前动画/控制
        if (isSkill)
        {
            if (enableSkillBuffer && skillStored >= 1 && !skillBuffered)
            {
                skillBuffered = true;
                Debug.Log("[PlayerSkill] 突刺预输入缓存（当前突刺完整结束后接下一发）", this);
            }
            return;
        }
        skillBuffered = false;
        if (attack != null && attack.IsAttacking) return;
        if (playerDodge != null && playerDodge.IsDodging) return;
        if (hurt != null && hurt.IsStunned) return;
        if (guard != null && (guard.IsGuardActive || guard.IsControlLocked)) return; // 格挡/E 互斥；破防全锁
        if (skillStored < 1) return;
        BattleLog.Mark("SKILL_TRY", "突刺起手");   // 探针：突刺（E）真正放出去那一刻

        // 按下技能的瞬间就挂上 200% 附魔（借用；战意已经 ≥200% 时档位不变 ⇒ 不会重启特效）。
        // 关闭点 = FinalizeSkill（EnableControl 事件位，即玩家感知的「突刺结束」）立即还档；
        // 第六轮修正：早先「等动画离开 Skill 状态再还」会多留约 1s，已废弃。
        SetThrustEnchantOverride(true);
        enchantHeld = true;
        enchantHeldSince = Time.time;
        if (debugEnchantLog) Debug.Log("[PlayerSkill] 突刺附魔挂上（按下技能当帧） t=" + Time.time.ToString("F2"), this);

        skillStored--;
        isSkill = true;
        skillFinished = false;
        // 整段突刺无敌：从起手到收尾全关 Hurtbox（不只是伤害窗），攻击无法造成受击/打断
        SetHurtboxEnabled(false);
        if (rootMotionRestoreRoutine != null)
        {   // 连发间隔极短时上一发的恢复协程可能还挂着：停掉并保持 root motion 关闭，
            // 否则它会在本次前冲期间把 applyRootMotion 置回 true，位移被逐帧写回
            StopCoroutine(rootMotionRestoreRoutine);
            rootMotionRestoreRoutine = null;
        }
        movementProvider.SetAttackLock(true);
        if (attack != null) attack.SetAttacking(true); // 借攻击标记：突刺期间按攻击锁处理
        if (attack != null) attack.ClearAttackBuffer(); // 清掉突刺前的普攻预输入，防收尾后抢播普攻
        battleAttributes.SetCurrentAttackDamage(skillDamage);
        battleAttributes.SetCurrentAttackImpact(skillImpact); // 冲击力：>BOSS 强韧度即打断受击（CombatHandler 命中侧读取）
        movementProvider.CancelAttackRotate(); // 一次性攻击转向不再介入：突刺朝向由 104f 瞄准事件独占
        animator.Play("SkillWindup", 0, 0f); // 前摇段起步：播完走 exit-time 过渡接主段 Skill（TransitionOffset 跳过前 100f）
        // 突刺音：按下瞬间起播（用户 2026-10-21 口径）。音效 1.44s、伤害窗结束 1.242s，
        // 按尾段覆盖公式 start = max(0, 1.242 - 1.44) = 0 ⇒ 就是 0 秒起播；
        // 不再等 EnableHitbox（那样 1.09s 才响，技能进后摇时音效才播一半）。
        var thrustAudio = Script.Audio.AudioManager.Get();
        if (thrustAudio != null) thrustAudio.PlayThrust();
        // 关 root motion：位移交给下面的 CharacterController 前冲，不让动画根运动再叠一层。
        // （真正会把位移写进 transform 的是 PlayerDodge.OnAnimatorMove——它按状态接管根运动；
        //   突刺期间的豁免在那边，见 PlayerDodge.OnAnimatorMove 的 skillComp.IsSkillActive 分支。）
        // 收尾后由 RestoreRootMotionWhenLeftSkill 延迟恢复。
        animator.applyRootMotion = false;
        animator.ResetTrigger("attacked"); // 清起手前残留的攻击触发器：否则新加的 Skill→A1 过渡瞬间抢跑
        animator.SetFloat(speedHash, 0f);  // 清残留 Speed：否则移动中施放会让 Skill→移动过渡在 nt=0 立即打断
        movementProvider.ResetMoveSpeed();
        if (skillRoutine != null) StopCoroutine(skillRoutine); // 理论不可达（isSkill 已挡重入），防外部调用残留旧协程
        skillRoutine = StartCoroutine(SkillRoutine());
    }

    /// <summary>
    /// 瞄准（由突刺 clip 104f 空事件调用，functionName=AimSkill——整个突刺只在这一个瞬间定向）：
    /// - **锁定目标**：无条件转头面向（任何角度、任何距离，照旧）；
    /// - **未锁定**：不吸任何敌人，转向**玩家视角前方**（Camera.main 的水平前向）——2026-10-23 用户口径。
    /// 只转向不瞬移；距离靠伤害窗内的前冲位移覆盖。
    /// </summary>
    public void AimSkill()
    {
        if (targetingSystem != null && targetingSystem.HasTarget && targetingSystem.CurrentTarget != null)
        {
            // 锁定目标无条件吸：锚点归一到 BOSS 根（属性组件挂子物体，直接用会带偏移）
            var ai = targetingSystem.CurrentTarget.GetComponentInParent<BossAIController>();
            Transform aim = ai != null ? ai.transform : targetingSystem.CurrentTarget.root;
            Vector3 dir = aim.position - transform.position; dir.y = 0f;
            if (dir.sqrMagnitude < 0.0001f) return;
            transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
            Debug.Log("[Skill] 瞄准 → " + aim.name + "（锁定：无条件转头）");
            return;
        }

        // 未锁定：朝玩家视角前方，不软吸附敌人
        Vector3 camFwd = Camera.main != null ? Camera.main.transform.forward : transform.forward;
        camFwd.y = 0f;
        if (camFwd.sqrMagnitude < 0.0001f) return;
        transform.rotation = Quaternion.LookRotation(camFwd.normalized, Vector3.up);
        Debug.Log("[Skill] 未锁定 ⇒ 朝玩家视角前方突刺（不吸敌人）");
    }

    /// <summary>
    /// 伤害窗首帧：锁定本次前冲的"起点 + 方向 + 总距离"，并武装穿体监控。
    /// 方向：**场上有 BOSS 就朝它冲**（不看玩家朝向、不看瞄准锥角），并把朝向对齐到冲刺方向。
    ///   为什么必须锁方向：AimSkill 只在 nt≈0.329 定向、伤害窗 nt≈0.415 才开，首帧朝向可能是
    ///   转向前的旧朝向（刚转身/被推走/在锥角外）；旧版沿"当前朝向"冲满 8m ⇒ 越冲离 BOSS 越远
    ///   （实测：锁定态按 E 也出现整段 8m 冲成背离 BOSS 的样本，结束离 BOSS 近 10m）。
    /// 总距离（2026-10-23 用户口径，两种落点）：
    ///   ① skillDashDistance ≥ 到 BOSS 距离 + skillStopBehindBoss ⇒ 穿体，停在 BOSS 身后 skillStopBehindBoss 米；
    ///   ② 不够 ⇒ 停在 BOSS 前方（安全间距 = BOSS 最大碰撞体半径 + 玩家 CC 半径 + skillMinBodyGap 外），
    ///      绝不进入 BOSS 身体、绝不卡碰撞箱。
    /// 场上没有 BOSS：保持旧行为（沿当前朝向冲满 skillDashDistance）。
    /// 另有 <see cref="GuardPassThrough"/> 作窗内反应式兜底（BOSS 中途移动 / 单帧步长跨过）。
    /// </summary>
    private void BeginSkillDash()
    {
        skillDashStartPos = transform.position;
        skillDashApplied = 0f;

        // 方向：锁定目标 → 朝目标；未锁定 → 沿玩家视角前方（Camera.main 水平前向），不朝敌人。
        bool locked = targetingSystem != null && targetingSystem.HasTarget && targetingSystem.CurrentTarget != null;
        Vector3 fwd = Camera.main != null ? Camera.main.transform.forward : transform.forward;
        fwd.y = 0f;
        skillDashDir = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : transform.forward;
        transform.rotation = Quaternion.LookRotation(skillDashDir, Vector3.up);

        // 未锁定：不找敌人、不穿体，沿视角前方冲满 skillDashDistance
        skillPassBoss = locked ? FindNearestBossAnchor(skillDashStartPos) : null;
        skillPassHalted = false;

        if (!locked || skillPassBoss == null)
        {
            skillDashTotal = skillDashDistance;
            skillPassArmed = false;
            Debug.Log("[Skill] 前冲开始：未锁定 ⇒ 朝玩家视角前方冲 " + skillDashTotal.ToString("F2") + "m（不吸敌人）", this);
            return;
        }

        Vector3 toBoss = skillPassBoss.position - skillDashStartPos; toBoss.y = 0f;
        float dist = toBoss.magnitude;
        if (dist > 0.0001f)
        {
            skillDashDir = toBoss / dist;                                            // ★ 锁定态：方向锁 BOSS
            transform.rotation = Quaternion.LookRotation(skillDashDir, Vector3.up);  // 朝向=位移（直线突刺，不侧滑）
        }

        // ★ 2026-10-23 用户口径：突刺只有两种落点——
        //   ① 距离够到「BOSS 身后 skillStopBehindBoss 米」⇒ 穿过去，钉在身后；
        //   ② 够不着 ⇒ 停在 BOSS 前方安全间距外，绝不进身体 / 不卡碰撞箱。
        float behind = Mathf.Max(skillStopBehindBoss, 0f);
        skillBodyClearance = ResolveBossBodyRadius(skillPassBoss) + ResolvePlayerRadius()
                             + Mathf.Max(skillMinBodyGap, 0.05f);
        skillCanPass = dist >= skillBodyClearance + 0.02f
                       && skillDashDistance >= dist + behind - 0.01f;
        if (skillCanPass)
            skillDashTotal = dist + behind;
        else
            skillDashTotal = Mathf.Clamp(dist - skillBodyClearance, 0f, skillDashDistance);

        // 穿体监控（兜底）：轴 = 冲刺反方向（= BOSS→起点），s 从 +dist 走到 -skillStopBehindBoss
        skillPassEntryDir = -skillDashDir;
        skillPassArmed = true;

        // 碰撞解耦（2026-10-22）：不解耦的话 BOSS 的 BlockerCapsule 会把 CC 前冲拦在贴身 0.72m 处，
        // 钉位永远触发不了 ⇒ 玩家卡在 BOSS 身体里。窗口 = 伤害窗首帧 → 突刺收尾（还原在 EndBodyDecouple）。
        BeginBodyDecouple(skillPassBoss);

        Debug.Log("[Skill] 前冲开始：距 " + skillPassBoss.name + " " + dist.ToString("F2") + "m / 可冲 "
            + skillDashDistance.ToString("F2") + "m / 身后 " + behind.ToString("F2") + "m / 安全间距 "
            + skillBodyClearance.ToString("F2") + "m ⇒ " + (skillCanPass ? "穿体" : "停在前方")
            + "，本次位移 " + skillDashTotal.ToString("F2") + "m（方向已锁 BOSS）", this);
    }

    /// <summary>
    /// 穿体监控（反应式；与朝向、与预测完全无关）：
    /// 用"BOSS→起点"这条轴量当前位置 s（起点侧为正、越过 BOSS 为负）。
    /// 窗内一旦贴轴（横向 ≤ skillPassLateralRadius）越过 BOSS 到身后 skillStopBehindBoss 米，
    /// 立刻停冲，并把位置钉回"身后 skillStopBehindBoss 米"这个平面（同大招收尾的钉位）。
    /// 反冲（背离 BOSS 冲）不会触发——那时 s 只会变大；擦身而过（横向超容差）也不触发。
    /// 只在伤害窗内监控：窗口结束后不再改位置，避免"BOSS 自己走过来"把玩家钉出去。
    /// </summary>
    private void GuardPassThrough()
    {
        if (!skillPassArmed || skillPassHalted || skillPassBoss == null || characterController == null) return;

        Vector3 rel = transform.position - skillPassBoss.position; rel.y = 0f; // BOSS→玩家
        float s = Vector3.Dot(rel, skillPassEntryDir);            // 起点侧为正、已越过 BOSS 为负
        float perp = (rel - skillPassEntryDir * s).magnitude;     // 离轴的横向距离
        float behind = Mathf.Max(skillStopBehindBoss, 0f);

        if (skillCanPass)
        {
            if (perp > Mathf.Max(skillPassLateralRadius, 0f) || s > -behind) return;

            skillPassHalted = true; // 已穿过：本帧起停冲
            Vector3 target = skillPassBoss.position - skillPassEntryDir * behind;
            target.y = transform.position.y;
            Vector3 delta = target - transform.position;
            if (delta.sqrMagnitude > 0.000001f && delta.magnitude <= 3f) // 只做小幅钉位（一帧位移量级），异常不瞬移
                characterController.Move(delta);

            Debug.Log("[Skill] 突刺穿体停位：" + skillPassBoss.name + " 身后 " + behind.ToString("F2")
                + "m（越过 " + (-s).ToString("F2") + "m，横向 " + perp.ToString("F2")
                + "m，钉位修正 " + delta.magnitude.ToString("F2") + "m）", this);
            return;
        }

        // 不能穿体：接近到安全间距就停在前方（绝不进入 BOSS 碰撞体）。
        if (perp > Mathf.Max(skillPassLateralRadius, 0f) || s > skillBodyClearance) return;

        skillPassHalted = true;
        Vector3 frontTarget = skillPassBoss.position + skillPassEntryDir * skillBodyClearance;
        frontTarget.y = transform.position.y;
        Vector3 frontDelta = frontTarget - transform.position;
        if (frontDelta.sqrMagnitude > 0.000001f && frontDelta.magnitude <= 2f)
            characterController.Move(frontDelta);

        Debug.Log("[Skill] 突刺距离不足 ⇒ 停在 BOSS 前方：" + skillPassBoss.name + " 安全间距 "
            + skillBodyClearance.ToString("F2") + "m（修正 " + frontDelta.magnitude.ToString("F2") + "m）", this);
    }

    /// <summary>
    /// 突刺碰撞解耦（与处决/攻击吸附/大招同一套口径）：把「会推人/会挡人」的东西临时停掉——
    /// ① 玩家 CharacterBlocker 组件 + **玩家自己的 BlockerCapsule 实体胶囊**（2026-10-23 补：只关组件不删胶囊，
    ///   玩家穿进 BOSS 时这颗胶囊留在 BOSS CC 里，BOSS 一走位就踩上去被顶起来）；
    /// ② BOSS 身上名为 BlockerCapsule 的实体阻挡胶囊；
    /// ③ Physics.IgnoreCollision(玩家 CC, BOSS 全部实体 collider)。
    /// 只停碰撞、不做任何位移；还原时逐项写回原状态（幂等）。
    /// 为什么必须解耦：BOSS 的 BlockerCapsule 世界半径 0.42m + 玩家 CC 半径 0.3m ⇒ CC.Move 前冲最多推到
    /// 贴身 0.72m 就被物理拦住，于是穿体永远到不了身后，玩家只能停在 BOSS 身体里。
    /// </summary>
    private void BeginBodyDecouple(Transform boss)
    {
        if (!skillPassThroughBody || boss == null || bodyDecoupled) return;
        bodyDecoupled = true;
        bodyDecoupleBoss = boss;

        var blocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (blocker != null)
        {
            bodyDecoupledBlockerPrev = blocker.enabled;
            blocker.enabled = false;
        }

        bodyHiddenCapsules.Clear();
        bodyHiddenPlayerCapsules.Clear();
        bodyIgnoredPairs.Clear();

        // ★ 2026-10-23：玩家自己的 BlockerCapsule 也必须关。只关 CharacterBlocker 组件不会删除运行时创建的实体胶囊；
        //   玩家穿进 BOSS 时这颗胶囊留在 BOSS 的 CC 里，BOSS 一走位就会「踩」上去被顶起来。
        foreach (var t in transform.GetComponentsInChildren<Transform>(true))
        {
            if (t == null || t.name != "BlockerCapsule" || !t.gameObject.activeSelf) continue;
            t.gameObject.SetActive(false);
            bodyHiddenPlayerCapsules.Add(t.gameObject);
        }

        foreach (var t in boss.GetComponentsInChildren<Transform>(true))
        {
            if (t == null || t.name != "BlockerCapsule" || !t.gameObject.activeSelf) continue;
            t.gameObject.SetActive(false);
            bodyHiddenCapsules.Add(t.gameObject);
        }

        if (characterController != null)
        {
            foreach (var c in boss.GetComponentsInChildren<Collider>(true))
            {
                if (c == null || !c.enabled) continue;
                Physics.IgnoreCollision(characterController, c, true);
                bodyIgnoredPairs.Add(c);
            }
        }

        if (debugBodyLog)
            Debug.Log("[Skill] 穿体解耦：玩家 Blocker=" + (blocker != null)
                + "，隐藏胶囊 " + bodyHiddenCapsules.Count + " 个，忽略碰撞体 " + bodyIgnoredPairs.Count + " 个", this);
    }

    /// <summary>
    /// 还原突刺穿体解耦（幂等）：**先分离、后恢复碰撞**。
    /// 顺序很重要——如果玩家此刻仍在 BOSS 身体圆柱里就直接恢复碰撞，CharacterController 的去穿透
    /// 会把玩家顶飞/顶穿（CharacterBlocker 里记录过同样的坑：深重叠被沿胶囊轴顶到天上）。
    /// </summary>
    private void EndBodyDecouple()
    {
        if (!bodyDecoupled) return;
        bodyDecoupled = false;

        SeparateFromBody();

        if (characterController != null)
        {
            foreach (var c in bodyIgnoredPairs)
                if (c != null) Physics.IgnoreCollision(characterController, c, false);
        }
        bodyIgnoredPairs.Clear();

        foreach (var go in bodyHiddenCapsules)
            if (go != null) go.SetActive(true);
        bodyHiddenCapsules.Clear();

        // 重新启用 BOSS 的 BlockerCapsule 会丢「BOSS CC × 自己胶囊」的 IgnoreCollision 对；
        // 不立刻补回，下一帧 CC.Move 的 overlap recovery 会把 BOSS 顶上天（2026-10-23 实机）。
        if (bodyDecoupleBoss != null)
            Script.Base.Hitbox.CharacterBlocker.RestoreSelfIgnore(bodyDecoupleBoss.gameObject);

        foreach (var go in bodyHiddenPlayerCapsules)
            if (go != null) go.SetActive(true);
        bodyHiddenPlayerCapsules.Clear();
        Script.Base.Hitbox.CharacterBlocker.RestoreSelfIgnore(gameObject);

        var blocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (blocker != null) blocker.enabled = bodyDecoupledBlockerPrev;

        bodyDecoupleBoss = null;
    }

    /// <summary>
    /// 收尾分离：玩家根节点到 BOSS 范围（CC 胶囊表面）不足 skillMinBodyGap 时，沿 BOSS→玩家方向推出去。
    /// 正常路径（钉位成功）玩家已在身后 skillStopBehindBoss 米，这里什么都不做；只有异常路径
    /// （BOSS 中途闪开、单帧跨过、钉位被跳过）才会真的推开一点，属于兜底。
    /// </summary>
    private void SeparateFromBody()
    {
        if (bodyDecoupleBoss == null || characterController == null) return;

        Vector3 rel = transform.position - bodyDecoupleBoss.position;
        rel.y = 0f;
        float dist = rel.magnitude;

        float bossCr = ResolveBossBodyRadius(bodyDecoupleBoss);
        float selfCr = ResolvePlayerRadius();
        float need = bossCr + selfCr + Mathf.Max(skillMinBodyGap, 0.05f);
        if (dist >= need) return;

        Vector3 dir = dist > 0.001f ? rel / dist : -skillPassEntryDir;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.0001f) dir = -skillDashDir;
        if (dir.sqrMagnitude < 0.0001f) return;

        Vector3 delta = dir.normalized * (need - dist);
        if (delta.magnitude > 3f) delta = delta.normalized * 3f;   // 一帧位移量级内的兜底，异常数据不瞬移
        characterController.Move(delta);
        Debug.Log("[Skill] 突刺收尾分离：玩家距 BOSS 范围 " + Mathf.Max(0f, dist - bossCr).ToString("F2")
            + "m < " + Mathf.Max(skillMinBodyGap, 0.05f).ToString("F2") + "m ⇒ 推开 " + delta.magnitude.ToString("F2") + "m", this);
    }

    /// <summary>
    /// BOSS 身体的最大水平半径：物理碰撞体（CC / 胶囊 / 盒体）+ **Hurtbox 视觉受击胶囊**。
    /// 为什么要带 Hurtbox（trigger）：停在前方时必须停在「看得见的身体」外，否则玩家仍会视觉上卡进 BOSS 模型里；
    /// 武器 Hitbox 等其他 trigger 不算（它们随招式开关、尺寸大，会把间距撑得离谱）。
    /// </summary>
    private static float ResolveBossBodyRadius(Transform boss)
    {
        if (boss == null) return 0.5f;
        float r = 0f;
        foreach (var c in boss.GetComponentsInChildren<Collider>(true))
        {
            if (c == null || !c.enabled) continue;
            if (c.isTrigger && c.name != "Hurtbox") continue;

            if (c is CharacterController cc)
            {
                Vector3 sc = cc.transform.lossyScale;
                r = Mathf.Max(r, cc.radius * Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.z)));
            }
            else if (c is CapsuleCollider cap)
            {
                Vector3 sc = cap.transform.lossyScale;
                r = Mathf.Max(r, cap.radius * Mathf.Max(Mathf.Abs(sc.x), Mathf.Abs(sc.z)));
            }
            else
            {
                Vector3 e = c.bounds.extents;
                r = Mathf.Max(r, Mathf.Max(e.x, e.z));
            }
        }
        return r > 0.001f ? r : 0.5f;
    }

    /// <summary>玩家 CC 世界水平半径。</summary>
    private float ResolvePlayerRadius()
    {
        if (characterController == null) return 0.3f;
        Vector3 s = characterController.transform.lossyScale;
        return characterController.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
    }

    /// <summary>
    /// 最近的 BOSS 锚点（**不限朝向、不限距离**：突刺方向与穿体监控都以它为准）。
    /// 锚点口径与 AimSkill 一致：属性组件挂在带偏移的子物体上，必须归一到 BossAIController/根。
    /// 之所以不限距离：突刺必须"朝 BOSS 冲"——BOSS 在 12m 外也要朝它靠近，
    /// 否则会沿旧朝向冲满 8m 飞走（正是"结束离 BOSS 10m"的来源）。
    /// </summary>
    private Transform FindNearestBossAnchor(Vector3 from)
    {
        Transform best = null;
        float bestDist = float.MaxValue;
        foreach (var p in UnityEngine.Object.FindObjectsOfType<Script.Base.BattleAttribute.Poise>())
        {
            var ai = p.GetComponentInParent<BossAIController>();
            var anchor = ai != null ? ai.transform : p.transform.root;
            if (anchor == null) continue;
            Vector3 to = anchor.position - from; to.y = 0f;
            float d = to.magnitude;
            if (d < bestDist) { bestDist = d; best = anchor; }
        }
        return best;
    }

    private System.Collections.IEnumerator SkillRoutine()
    {
        const float safetyCap = 5f; // 墙钟兜底上限：正常最长 2.63s + 卡肉停顿；异常情况（如动画被永久冻结）也保证解锁
        float safety = 0f;

        // 等动画真正进入前摇/主段状态（Play 从下一帧生效）。
        // 前摇 0~100f 可能已经 exit-time 切进主段 Skill（≈0.42s），此时必须接受 Skill；
        // 只等 Windup 会让循环在 Skill 段一直空转到 0.5s 兜底 Finalize（实机=起手瞬间变待机）。
        while (animator == null
               || (animator.GetCurrentAnimatorStateInfo(0).shortNameHash != WindupHash
                   && animator.GetCurrentAnimatorStateInfo(0).shortNameHash != SkillHash))
        {
            if (safety > 0.5f) { FinalizeSkill(); yield break; }
            safety += Time.deltaTime;
            yield return null;
        }

        // 事件窗扫描延后到"第一帧处于主段状态"时才做——拆两段后最大的坑：
        // 协程在前摇段时 GetCurrentAnimatorClipInfo(0)[0] 是前摇子片段（0.833s、无事件），
        // 进态即扫会扫不到事件、走回退值把前冲窗整个错位；首次进主段时 clips[0] 才是
        // 整段 Root 片段，ev.time/len 按整段长归一化、与主段 normalizedTime（含 offset 起点）同尺度。
        float enableNt = 0.3f, disableNt = 0.6f; // 回退默认窗 30%~60%（事件缺失时由协程自行开关 hitbox）
        bool eventsDriveHitbox = false;
        // 154f 解锁事件位（EnableControl）：强控到此结束，恢复行动
        float controlNt = 2f;
        bool windowsScanned = false;

        lastDashK = 0f;
        skillDashApplied = 0f;
        skillDashTotal = skillDashDistance; // 会穿体时由伤害窗首帧的 BeginSkillDash 覆盖
        skillPassArmed = false;             // 穿体监控同样由伤害窗首帧重新武装
        skillPassHalted = false;
        skillPassBoss = null;
        int phase = 0; // 仅回退模式用：0=窗口未开 1=hitbox 已开 2=hitbox 已关
        // 起手先等一帧：animator.Play 的状态切换要到下一次 Animator 更新才反映到
        // GetCurrentAnimatorStateInfo；协程若在 Play 同帧立即读，会仍读到 Locomotion，
        // 被误判成“已被打断”直接 Finalize ⇒ 实机表现=音效刚响、起手瞬间变待机。
        yield return null;
        while (true)
        {
            if (!isSkill) yield break; // 154f 事件已先收尾/外部取消：协程不再抢动画
            var st = animator.GetCurrentAnimatorStateInfo(0);
            if (st.shortNameHash == SkillHash)
            {
                // ===== 主段分支：前冲位移/冲刺无敌/hitbox/解锁全只在这段执行 =====
                float nt = st.normalizedTime;

                if (!windowsScanned)
                {
                    windowsScanned = true;
                    var clips = animator.GetCurrentAnimatorClipInfo(0);
                    if (clips != null && clips.Length > 0 && clips[0].clip != null)
                    {
                        var c = clips[0].clip;
                        float len = Mathf.Max(c.length, 0.01f);
                        foreach (var ev in c.events)
                        {
                            if (ev.functionName == "EnableHitbox") { enableNt = ev.time / len; eventsDriveHitbox = true; }
                            else if (ev.functionName == "DisableHitbox") disableNt = ev.time / len;
                            else if (ev.functionName == "EnableControl") controlNt = ev.time / len;
                        }
                    }
                }

                // 前冲位移：窗口=伤害窗（事件驱动时=EnableHitbox→DisableHitbox 事件位），
                // 动画进多少推进多少——攻速 buff 加速时冲得也快，节奏永远跟动画同步。
                // 位移量 = dashK × 本次前冲总距离 skillDashTotal（dashK 是 nt 的纯函数，增量累加）。
                // 方向 = 伤害窗首帧锁定的 skillDashDir（**朝 BOSS**，见 BeginSkillDash）——不取逐帧朝向，
                // 否则 AimSkill 转向不及/被推走时会沿错误方向冲满全程。总距离 skillDashTotal 同样在首帧定死。
                // ★ 穿体两条保险：① 首帧总距离夹断（够得着就停在 BOSS 身后 skillStopBehindBoss 米）；
                //   ② 窗内反应式监控 GuardPassThrough（BOSS 中途移动 / 单帧步长跨过时兜底）。
                if (characterController != null)
                {
                    float dashK = Mathf.Clamp01((nt - enableNt) / Mathf.Max(disableNt - enableNt, 0.0001f));
                    if (lastDashK <= 0f && dashK > 0f) BeginSkillDash(); // 伤害窗首帧：锁起点 + 判定/武装穿体
                    if (dashK > 0f && dashK < 1f) GuardPassThrough();    // 窗内每帧：已穿过就停冲 + 钉位
                    float moved = dashK * skillDashTotal - skillDashApplied;
                    if (moved > 0f && !skillPassHalted)
                    {
                        characterController.Move(skillDashDir * moved);
                        skillDashApplied += moved;
                    }
                    lastDashK = dashK;
                }

                // 整段无敌：TrySkill 起手已关 Hurtbox，FinalizeSkill 收尾恢复；不再按伤害窗开关。

                // hitbox 开关：事件驱动时交给 clip 动画事件（KatanaAnimationEvents），协程不再抢；
                // 事件缺失才由协程按默认窗开关（兜底）
                if (!eventsDriveHitbox)
                {
                    if (phase == 0 && nt >= enableNt) { phase = 1; EnableSkillHitbox(); }
                    if (phase == 1 && nt >= disableNt) { phase = 2; DisableSkillHitbox(); }
                }

                // 154f 解锁：强控到此结束，恢复移动/攻击/闪避行动；之后尾巴不再锁人。
                if (!skillFinished && nt >= controlNt)
                {
                    FinishAtEnableControl();
                    yield break;
                }

                if (nt >= 1f) break; // 动画播完：控制器自身正切回 Locomotion，立即恢复正常
            }
            else if (st.shortNameHash != WindupHash)
            {
                break; // 已被退出过渡/外部打断（受击 AnyState 等）接走
            }
            // 前摇段（SkillWindup）：什么都不做（lastDashK 保持 0），等 exit-time 过渡进主段

            safety += Time.deltaTime;
            if (safety > safetyCap) break; // 异常兜底
            yield return null;
        }
        FinalizeSkill();
    }

    /// <summary>154f EnableControl 事件位收尾：强控结束、恢复行动（与动画事件同帧幂等）。</summary>
    private void FinishAtEnableControl()
    {
        skillFinished = true;
        FinalizeSkill();
    }

    /// <summary>突刺自然播完/异常兜底收尾：解锁、清标记、关 hitbox、恢复 Hurtbox（幂等）。
    /// 154f 由 EnableControl 事件调用；正常播完/异常也走这里。root motion 延迟到状态真正离开 Skill 后恢复。</summary>
    private void FinalizeSkill()
    {
        skillRoutine = null;
        if (!isSkill) return;
        isSkill = false;
        skillFinished = true;
        EndBodyDecouple();   // 穿体解耦收口（幂等）：先分离再恢复碰撞
        // 附魔在 154f 强控结束时还档（玩家感知的突刺结束）。
        ReleaseEnchant("突刺 154f 强控结束");
        movementProvider.SetAttackLock(false);
        if (attack != null) attack.SetAttacking(false);
        DisableSkillHitbox();
        SetHurtboxEnabled(true); // 无敌到 154f，解锁即恢复 Hurtbox（含 CancelSkill 路径）
        if (rootMotionRestoreRoutine != null) StopCoroutine(rootMotionRestoreRoutine);
        rootMotionRestoreRoutine = StartCoroutine(RestoreRootMotionWhenLeftSkill());
    }

    /// <summary>等突刺前摇+主段状态都退出（含无输入播完收招全程）再恢复增量 root motion——
    /// Bake Into Pose 的导入动画只要还在 Skill 状态就每帧把 transform 写回 clip 位姿，
    /// 提前恢复会撤销已推完的前冲位移。解锁后玩家可能接移动/攻击（出边立即离开）也可能
    /// 无输入播完（约 1.1s 后 exit-time 出边），所以不设短兜底、只防永久卡死（10s 看门狗）。</summary>
    private System.Collections.IEnumerator RestoreRootMotionWhenLeftSkill()
    {
        float watchdog = 0f;
        while (watchdog < 10f)
        {
            if (animator == null || !animator.isActiveAndEnabled)
                break;
            int curHash = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
            if (curHash != WindupHash && curHash != SkillHash) // 前摇/主段两段都不在才恢复
                break;
            if (ultimate != null && ultimate.IsUltimateActive) { yield return null; continue; } // 大招接管 root motion 期间挂起
            watchdog += Time.deltaTime;
            yield return null;
        }
        if (animator != null) animator.applyRootMotion = true; // 演出期关过（见 TrySkill），结束时恢复
        rootMotionRestoreRoutine = null;
    }

    /// <summary>
    /// 突刺 clip 的 EnableControl 动画事件位（154f）：强控结束、恢复行动。
    /// 154f 之前不可被任何动画/输入打断；154f 之后按正常行动处理（与普攻同名事件分流）。
    /// </summary>
    public void EnableControl()
    {
        if (!isSkill) return;
        FinishAtEnableControl();
    }

    /// <summary>
    /// 外部打断突刺（闪避取消/受击打断）：立即收尾标记与 hitbox，动画交给打断方。
    /// returnToLocomotion=true 时先切回 Locomotion——Skill 状态没有 isDodging 出边，
    /// 闪避打断时不手动切出的话，闪避过渡要等突刺自动播完才生效。
    /// </summary>
    public void CancelSkill(bool returnToLocomotion)
    {
        if (!isSkill) return;
        skillBuffered = false; // 外部强制取消不接预输入
        if (skillRoutine != null) StopCoroutine(skillRoutine);
        FinalizeSkill();
        if (returnToLocomotion && animator != null) animator.CrossFade("Locomotion", 0.05f);
    }

    private void EnableSkillHitbox()
    {
        if (skillHitbox == null) skillHitbox = GetComponentInChildren<Script.Base.Hitbox.HitboxController>(true);
        if (skillHitbox != null) skillHitbox.EnableHitbox();
    }

    private void DisableSkillHitbox()
    {
        if (skillHitbox == null) skillHitbox = GetComponentInChildren<Script.Base.Hitbox.HitboxController>(true);
        if (skillHitbox != null) skillHitbox.DisableHitbox();
    }

    /// <summary>冲刺无敌：玩家层级内所有 Hurtbox 层碰撞体禁用/恢复（照 PlayerUltimateSkill 同款）。</summary>
    private void SetHurtboxEnabled(bool enabled)
    {
        int hurtLayer = LayerMask.NameToLayer("Hurtbox");
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            if (col.gameObject.layer == hurtLayer) col.enabled = enabled;
        }
    }

    private void UpdateSkillCharges()
    {
        if (skillStored >= skillMaxCharges) return;
        skillCharge += Time.deltaTime / Mathf.Max(skillCooldown, 0.01f);
        if (skillCharge >= 1f)
        {
            skillStored++;
            skillCharge = 0f;
        }
    }

    // ================================================================ 突刺借用 200% 附魔
    /// <summary>
    /// 开关「借用 200% 附魔」。引用解析：Inspector 显式引用优先；否则在玩家层级里找
    /// 【非 alwaysOn】的那一套（场景里有两套 WeaponEnchantVFXController：一套 alwaysOn=1 常开、
    /// 一套挂武器 SlashSocket；抓错就会作用到常开实例上）。任何异常只写警告，绝不影响突刺链路。
    /// </summary>
    private void SetThrustEnchantOverride(bool on)
    {
        try
        {
            if (weaponEnchant == null) weaponEnchant = ResolveWeaponEnchant();
            if (weaponEnchant == null || weaponEnchant.IsAlwaysOn) return;
            weaponEnchant.SetThrustOverride(on);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[PlayerSkill] 突刺附魔借用失败（已忽略，不影响突刺）：" + e.Message, this);
        }
    }

    /// <summary>找「非 alwaysOn」的附魔控制器（优先武器那套）。找不到返回 null。</summary>
    private WeaponEnchantVFXController ResolveWeaponEnchant()
    {
        WeaponEnchantVFXController[] all = GetComponentsInChildren<WeaponEnchantVFXController>(true);
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] != null && !all[i].IsAlwaysOn) return all[i];
        }
        if (all.Length > 0)
        {
            Debug.LogWarning("[PlayerSkill] 只找到 alwaysOn 的附魔控制器，突刺借用 200% 附魔不生效。", this);
        }
        return null;
    }

    // （已移除 2026-10-16）早先的「等动画离开 SkillWindup/Skill 再还档」逻辑：
    // 实测会让附魔比突刺多留约 1s（用户反馈「突刺结束了特效还在」），已改回 FinalizeSkill 立即还档。

    /// <summary>真正把附魔还回与战意一致的档位（幂等）。</summary>
    private void ReleaseEnchant(string reason)
    {
        if (!enchantHeld) return;
        enchantHeld = false;
        SetThrustEnchantOverride(false);
        if (debugEnchantLog) Debug.Log("[PlayerSkill] 突刺附魔还档（" + reason + "） t=" + Time.time.ToString("F2"), this);
    }

    private void OnDisable()
    {
        enchantHeld = false;
        SetThrustEnchantOverride(false); // 组件被禁用时兜底还档，防止附魔卡在 200% 档
        EndBodyDecouple();               // 兜底还原碰撞解耦（域重载/组件禁用时不会漏还原）
    }
}
