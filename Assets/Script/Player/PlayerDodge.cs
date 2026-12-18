using Script.Base.Interface;
using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerDodge : MonoBehaviour
{
    private Animator animator;
    private IMovementProvider movementProvider;
    private CharacterController controller;

    [Header("闪避")]
    private bool isDodging;
    private bool isInputBuffered;
    private float inputBufferedStartTime;

    /// <summary>
    /// 玩家是否处于闪避/连续闪避（含 DodgeToSprinting 冲刺过渡）状态。
    /// CameraFollowProxy 用此冻结 Proxy Y——闪避/冲刺的下蹲起身动画
    /// （RootT.y -0.055→0.55）会让视角先向下再回正，冻结后视角保持水平。
    /// </summary>
    public bool IsDodging => isDodging;

    /// <summary>
    /// 翻滚**行动锁**（125f 前为 true）：各行动组件（PlayerMove/PlayerSkill/PlayerExecution/格挡入口）
    /// 读它而不是 IsDodging —— 这样 125f 解锁后玩家即可行动，而翻滚动画仍能继续播完（备选方案）。
    /// </summary>
    public bool IsRollActionLocked => isDodging && !rollCanAct;
    
    [SerializeField] private float inputBufferedDuration = 0.35f;
    private float nextDodgeTime;

    [Header("翻滚（2026-10-13 替换原套膜闪避）")]
    [Tooltip("翻滚距离倍数：位移 = 素材 root motion 位移 × 本值（素材 GhostSamurai_APose_Dodge_F_Root 原始位移约 4.93m）。1 = 原始距离；调小滚得近、调大滚得远")]
    [SerializeField] private float rollDistanceScale = 1f;

    [Tooltip("翻滚素材帧率（GhostSamurai_APose_Dodge_F_Root = 120fps）。用于把「无敌帧结束帧」换算成秒")]
    [SerializeField] private float rollFrameRate = 120f;

    [Tooltip("无敌帧结束帧（**兜底**）：正常由动画切片 SelectedAnimation/...Dodge_F_Root.anim 上的 " +
             "OnRollInvincibleEnd 事件在第 120 帧解除；此值仅在事件缺失/未触发时兜底，应与事件帧一致(120)")]
    [SerializeField] private float rollInvincibleEndFrame = 120f;

    [Tooltip("强力控制解除帧（**兜底**）：正常由切片的 OnRollControlLockEnd 事件在第 125 帧解除；" +
             "此值仅作事件缺失兜底，应与事件帧一致(125)")]
    [SerializeField] private float rollControlEndFrame = 125f;

    [Tooltip("翻滚兜底硬超时（秒）：动画事件丢失/状态异常时，超时强制结束翻滚。应略大于素材时长(1.3333s)")]
    [SerializeField] private float rollMaxDuration = 1.6f;

    [Header("Shift 判定层（翻滚 / 疾跑）")]
    [Tooltip("★ 翻滚判定窗口（秒）：按下 Shift 后在此窗口内**松开** ⇒ 短按 ⇒ 翻滚；" +
             "超过此窗口仍按住 ⇒ 本次按下**不翻滚**（走长按路径）。窗口很短，翻滚需「轻点」；觉得难点就调大此值")]
    [SerializeField] private float shiftRollTapTime = 0.05f;

    [Tooltip("疾跑判定（秒）：按下后持续按住超过此值 ⇒ 长按 ⇒ 疾跑（并按 sprintStaminaPerSecond 平滑耗体力）")]
    [SerializeField] private float sprintHoldThreshold = 0.5f;

    [Tooltip("疾跑每秒消耗体力（平滑消耗，按 deltaTime 每帧扣减）")]
    [SerializeField] private float sprintStaminaPerSecond = 10f;

    [Tooltip("★ 翻滚内置冷却（秒）：从本次起滚时刻（切片 0 帧）算起，冷却内不能再翻滚。0 = 关闭冷却（连滚只受" +
             "「125f 强控窗口」限制，见 rollControlEndFrame）。" +
             "注意：**该值由 PlayerConfig.xlsx 的 PlayerBase 表 rollCooldown 在 Awake 覆盖**——改 Inspector 无效，要改表。" +
             "（历史取值 = 翻滚实际时长 + 0.2s：1.3333s ÷ speed 1.3 ≈ 1.03s ⇒ 1.23s）")]
    [SerializeField] private float rollCooldown = 1.23f;

    [Header("翻滚动画过渡（脚本直驱 Animator，不走 AnyState）")]
    [Tooltip("起滚混合时长（秒）：从走/待机/格挡等任意状态 CrossFade 淡入 Roll")]
    [SerializeField] private float rollEnterFade = 0.08f;

    [Tooltip("连续翻滚混合时长（秒）：Roll ↔ RollChain 交替进入，既从头播又带混合（取代原来的 Play(0) 硬切）")]
    [SerializeField] private float rollChainFade = 0.12f;

    [Tooltip("RollChain 收尾混合（秒）：RollChain 在 Animator 里没有出边，由脚本切回 Locomotion；默认 0.35 与 Roll 自身那条出边(0.365s)对齐，保证两种收尾手感一致")]
    [SerializeField] private float rollChainExitFade = 0.35f;

    [Header("翻滚动画入场校验（2026-10-23 修「连点 Shift 卡住、走路动画原地不动」）")]
    [Tooltip("翻滚状态在 Animator 里的播放速度（Player.controller 中 Roll/RollChain 的 m_Speed，默认 1.3）。" +
             "只用于把「无敌帧 / 强力控制解除帧」换算成秒；与动画当前状态解耦，" +
             "这样即使某次翻滚动画没起来（Animator 停在 Locomotion、state.speed=1.0），兜底也不会被拉长成 1.04s")]
    [SerializeField] private float rollStateSpeed = 1.3f;

    [Tooltip("翻滚动画入场校验宽限（秒）：起滚后超过这个时间，Animator 里既不是本段翻滚状态、也没在往它过渡 ⇒ " +
             "判定「CrossFade 被在途过渡吃掉」，立刻补切")]
    [SerializeField] private float rollEntryGrace = 0.06f;

    [Tooltip("翻滚动画补切次数上限（次）：补切用完仍是空 ⇒ 直接 animator.Play 硬进（宁可少一次混合，也不能只锁人不起动画）")]
    [SerializeField] private int rollEntryRetryLimit = 1;

    [Tooltip("翻滚动画彻底起不来时的兜底（秒）：到点仍没有翻滚动画在播 ⇒ 立刻 EndRoll 交还控制" +
             "（绝不让玩家停在「走路动画原地不动」的状态直到硬超时）")]
    [SerializeField] private float rollEntryGiveUpTime = 0.35f;

    [Header("体力消耗")]
    [Tooltip("每次闪避消耗体力（由 PlayerConfig.xlsx 的 dodgeStaminaCost 配置）")]
    public float dodgeStaminaCost = 10f;

    private Script.Base.BattleAttribute.Stamina stamina;
    private PlayerGuardController guard;
    
    // 翻滚动画有两个「同切片」状态（Player.controller）：Roll 与 RollChain。
    // 为什么两个：Animator.CrossFade 到「正在播的同一状态」不会重播（本项目实测两次），
    // 而 Play(0) 硬重启没有混合 ⇒ 连滚硬切。交替进入两个不同状态 ⇒ 每次重播 + 带过渡。
    private const string RollStateName = "Roll";
    private const string RollChainStateName = "RollChain";

    private int dodgeHash;
    private int rollStateHash;         // 翻滚状态名哈希（兜底判定用）
    private int rollChainStateHash;    // 连滚交替状态哈希（同切片，仅用于「换一个状态」重播 + 混合）
    private int activeRollStateHash;   // **本段**实际进入的翻滚状态（CheckRollFinished 只认它——见那里的注释）
    private float dodgeStartTime;      // 本次翻滚开始时刻（无敌帧计时基准）
    private int hurtLayer = -1;        // Hurtbox 层索引（懒解析）
    private bool hurtboxesDisabled;    // 当前是否处于无敌（受击盒已禁用）

    private bool shiftHeld;            // Shift(Run) 当前是否按住
    private float shiftPressTime;      // 本次按下的时刻（长按判定基准）
    private bool longPress;            // 本次按下已判定为长按（⇒ 松开前持续疾跑）
    private bool isSprinting;          // 疾跑中（移动侧 SetSprintState）
    private bool controlLocked;        // 翻滚强力控制持锁中（PlayerGuardController 独立锁）
    private bool rollCanAct;           // 125f 之后为 true：行动权已放开（动画仍在播，等玩家输入才切出）
    private bool rollStateSeenPlaying; // 本段翻滚是否已观察到 Roll 状态在播（norm<1）——防上一段淡出态误判
    private PlayerAttack attackComp;   // 「输入中断」判定用
    private PlayerSkill skillComp;
    private PlayerUltimateSkill ultimateComp;
    private PlayerHurtController hurtComp;   // 受击动画接管判定（补切兜底用）
    private Script.Base.BattleAttribute.Health health;   // 死亡判定（补切兜底用，防与 Die 动画打架）
    private int rollEntryRetries;            // 本段翻滚已补切次数（超过 rollEntryRetryLimit ⇒ 硬切 Play）
    private float lastRollExitTime = -999f;  // 上一次「脚本切回 Locomotion」的时刻（防 EndRoll 与安全网同帧两次 CrossFade）

    void Start()
    {
        animator = GetComponent<Animator>();
        controller = GetComponent<CharacterController>();
        movementProvider = GetComponent<IMovementProvider>();
        // Stamina 组件挂在 BattleAttributes 子物体上（与 Health/Mana 同物体），需在子物体查找
        stamina = GetComponentInChildren<Script.Base.BattleAttribute.Stamina>(true);
        guard = GetComponent<PlayerGuardController>();
        dodgeHash = Animator.StringToHash("isDodging");
        rollStateHash = Animator.StringToHash(RollStateName);        // 翻滚状态（motion = GhostSamurai_APose_Dodge_F_Root）
        rollChainStateHash = Animator.StringToHash(RollChainStateName); // 连滚交替状态（同一切片）
        attackComp = GetComponent<PlayerAttack>();
        skillComp = GetComponent<PlayerSkill>();
        ultimateComp = GetComponent<PlayerUltimateSkill>();
        hurtComp = GetComponent<PlayerHurtController>();
        health = GetComponentInChildren<Script.Base.BattleAttribute.Health>(true);
    }
    
    void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        CheckInputBufferTimeout();
        UpdateInvincibility();
        CheckRollFinished();
        UpdateSprint();
        UpdateRollCancel();
        EnsureRollChainExit();
    }

    /// <summary>
    /// 安全网：RollChain 没有 Animator 出边，任何漏走 EndRoll 的路径都会卡在翻滚末帧姿态。
    /// 非翻滚 + 非过渡中 + 当前仍停在 RollChain ⇒ 脚本切回 Locomotion。
    ///
    /// ⚠ 2026-10-23：EndRoll 自己已经切过一次（RollChain→Locomotion），而 <see cref="Update"/> 里本方法
    /// 紧跟 UpdateRollCancel 执行、此刻 Animator 的过渡还没真正开始（IsInTransition 仍为 false）⇒
    /// 同一帧会对同一个目标再打一次 CrossFade。两次连续 CrossFade 是「下一次翻滚的 CrossFade 被吃掉」的
    /// 嫌疑条件之一（实机日志里两段卡死翻滚前面都是 END + ROLLCHAIN 安全切出 同帧出现），所以这里加一道
    /// 「刚切出过就静默」的时间闸。
    /// </summary>
    private void EnsureRollChainExit()
    {
        if (isDodging || animator.IsInTransition(0)) return;
        if (Time.time - lastRollExitTime < 0.5f) return;     // 刚由 EndRoll 切出过，别重复 CrossFade
        if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash != rollChainStateHash) return;
        DodgeProbe("ROLLCHAIN 安全切出 → Locomotion");
        lastRollExitTime = Time.time;
        animator.CrossFadeInFixedTime("Locomotion", rollChainExitFade, 0, 0f);
    }

    /// <summary>
    /// Shift 判定层推进（三层）：
    ///   ① <b>翻滚窗口</b>：按下后 <see cref="shiftRollTapTime"/> 内**松开** ⇒ 短按 ⇒ 翻滚（在 GetShift 的 canceled 分支触发）；
    ///      超过窗口仍按住 ⇒ 本次按下**不翻滚**。
    ///   ② <b>长按</b>：持续按住超过 <see cref="sprintHoldThreshold"/> ⇒ 疾跑。
    ///   ③ <b>疾跑消耗</b>：按 <see cref="sprintStaminaPerSecond"/> 平滑扣体力（每帧 × deltaTime），耗尽或松开即停。
    /// 关键：翻滚**不再**在按下瞬间触发 —— 否则其控制锁（持续到 125f）会把疾跑完全堵住（实测 0.5~0.8s 松手时疾跑进不来）。
    /// </summary>
    private void UpdateSprint()
    {
        // 长按判定（必须晚于翻滚窗口，保证「按住 ⇒ 不翻滚」）
        if (shiftHeld && !longPress && Time.time - shiftPressTime >= Mathf.Max(shiftRollTapTime, sprintHoldThreshold))
        {
            longPress = true;
            if (!isDodging) SetSprinting(true);   // 翻滚中不打断，滚完由 EndRoll 接上
        }

        // Shift 已松开 ⇒ 立即停止疾跑（双保险：即使 canceled 事件未送达也会停）
        if (!shiftHeld)
        {
            SetSprinting(false);
            return;
        }

        // 平滑消耗体力；耗尽 ⇒ 停止疾跑
        if (isSprinting && stamina != null)
        {
            if (!stamina.DrainStamina(sprintStaminaPerSecond * Time.deltaTime))
                SetSprinting(false);
        }
    }

    /// <summary>切换疾跑（移动侧统一由 SetSprintState 表达；重复调用无副作用）。</summary>
    private void SetSprinting(bool on)
    {
        if (isSprinting == on) return;
        isSprinting = on;
        if (movementProvider != null) movementProvider.SetSprintState(on);
        DodgeProbe(on ? "SPRINT START" : "SPRINT END");
    }

    /// <summary>
    /// 翻滚结束兜底（**不依赖动画事件**）：动画事件写在 FBX 的 .meta 里（该路径被 .gitignore 忽略、
    /// 且实测 SetAnimationEvents 未必落盘）⇒ 编辑器重启后事件可能丢失，会导致"永远卡在翻滚"。
    /// 三重兜底：① 翻滚状态播完（normalizedTime ≥ 1）；② 起滚 CrossFade 未落地时补切一次；
    /// ③ 硬超时 rollMaxDuration。
    /// </summary>
    private void CheckRollFinished()
    {
        if (!isDodging) return;
        var st = animator.GetCurrentAnimatorStateInfo(0);
        var nx = animator.GetNextAnimatorStateInfo(0);
        // ⚠ 只认「本段现役状态」activeRollStateHash，**不能**认「任何一个翻滚状态」：
        //   CrossFade(Roll→RollChain) 期间 GetCurrentAnimatorStateInfo(0) 报的是**被淡出的旧状态**，
        //   而旧切片恰好会在这 0.12s 淡出窗口里跑完最后一帧（norm 0→1）⇒ 旧段"播完"被误判成本段播完，
        //   新翻滚刚起手就猝死（实测：t=2.382 起滚、t=2.444 END，2.444-1.415=1.029s≈切片全长 1.026s）。
        //   旧段是被换下去的那一段，它自己播完与本段无关。
        if (st.shortNameHash == activeRollStateHash)
        {
            if (st.normalizedTime < 1f)
            {
                rollStateSeenPlaying = true;   // 已确认本段翻滚真的在播
            }
            else if (rollStateSeenPlaying)
            {
                // 播完 ⇒ 正常结束。
                // ⚠ rollStateSeenPlaying 防护：淡出中的旧状态可能已 >1，本段必须先被观察到在播（norm<1）。
                OnDodgeEnd();
                return;
            }
        }

        // ★ 入场校验（2026-10-23 新增，修「连点 Shift 时偶尔卡住：播放走路动画但不动，过一会儿才继续翻滚」）：
        //   现场证据（打包实测 F:\WYnightDemo\ProbeLogs\dodge_probe_log.txt，128 段翻滚里有 2 段）：
        //     START 之后 CONTROL LOCK OFF 迟到 1.042s（= 125f ÷ 120fps ÷ **1.0**，而不是 ÷1.3 的 0.801s）
        //     ⇒ 那一段翻滚 Animator 全程停在 Locomotion（state.speed=1.0），脚本却已经 isDodging=true
        //       ⇒ PlayerMove 早退（不动）+ Locomotion 的 Speed 参数残留（走路动画原地播）= 用户看到的「卡住」。
        //   触发条件：上一段由 RollChain 收尾（EndRoll 的 CrossFade 还在飞），紧接着又点 Shift ⇒
        //     这一次 CrossFade 被在途过渡吃掉，脚本却已经把锁上了。
        //   修法：**每帧校验**动画是否真的往本段翻滚状态去（当前是它 / 正在过渡到它），
        //     超过 rollEntryGrace 还没有 ⇒ 先补切，补切用完 ⇒ animator.Play 硬进（宁可丢一次混合，也不能只锁人不起动画）。
        bool goingToRollState = nx.shortNameHash == activeRollStateHash;
        if (!rollStateSeenPlaying && !goingToRollState
            && (hurtComp == null || !hurtComp.IsHurtAnimationPlaying)
            && (health == null || !health.IsDead())
            && (guard == null || !guard.IsHardControlLocked))
        {
            float sinceStart = Time.time - dodgeStartTime;
            if (sinceStart > rollEntryGrace)
            {
                if (rollEntryRetries < rollEntryRetryLimit)
                {
                    rollEntryRetries++;
                    DodgeProbe("ROLL 入场未落地 ⇒ 补切（第 " + rollEntryRetries + " 次）");
                    PlayRollState(CurrentRollStateName(), rollEntryRetries > 1 ? rollChainFade : rollEnterFade);
                }
                else
                {
                    rollEntryRetries++;
                    DodgeProbe("ROLL 入场仍未落地 ⇒ 硬切 Play");
                    ForceRollState();
                }
            }
            // 最后的保险：连硬切都没生效 ⇒ 立刻交还控制，绝不让玩家停在「走路动画原地不动」到 rollMaxDuration
            if (Time.time - dodgeStartTime > rollEntryGiveUpTime)
            {
                DodgeProbe("ROLL 动画始终起不来 ⇒ 交还控制");
                OnDodgeEnd();
                return;
            }
        }

        if (Time.time - dodgeStartTime > rollMaxDuration)
            OnDodgeEnd();
    }

    /// <summary>本段现役翻滚状态名（Roll / RollChain）。</summary>
    private string CurrentRollStateName()
    {
        return activeRollStateHash == rollChainStateHash ? RollChainStateName : RollStateName;
    }

    /// <summary>硬切进本段翻滚状态（<c>Animator.Play</c> 不经过渡，必定生效）。</summary>
    private void ForceRollState()
    {
        string name = CurrentRollStateName();
        activeRollStateHash = Animator.StringToHash(name);
        animator.Play(name, 0, 0f);
    }
    
    public void GetShift(InputAction.CallbackContext ctx)
    {
        // Run 键（Shift）判定层【方案 C】：
        //   按下 → **什么都不做**（等松开/长按来判定；否则翻滚的控制锁会把疾跑堵死）
        //   ① < shiftRollTapTime(0.05s) 松开 ⇒ 误触，忽略
        //   ② 0.05s ~ sprintHoldThreshold(0.5s) 松开 ⇒ 短按 ⇒ 翻滚（**松开瞬间**触发）
        //   ③ ≥ sprintHoldThreshold 仍按住 ⇒ 长按 ⇒ 疾跑（见 UpdateSprint），松开即停
        // PlayerInput 的 InvokeUnityEvents 会把 started/performed/canceled 都送到这里。
        if (ctx.started)
        {
            shiftHeld = true;
            shiftPressTime = Time.time;
            longPress = false;
            DodgeProbe("SHIFT DOWN");
            return;
        }
        if (ctx.canceled)
        {
            bool wasHeld = shiftHeld;
            float held = Time.time - shiftPressTime;
            shiftHeld = false;
            longPress = false;
            SetSprinting(false);
            bool isTap = wasHeld && held >= shiftRollTapTime && held < sprintHoldThreshold;
            DodgeProbe("SHIFT UP held=" + held.ToString("0.000")
                + (isTap ? " → TAP 翻滚" : (held < shiftRollTapTime ? " → 太短忽略" : " → HOLD 疾跑")));
            if (isTap) TryDodge();
        }
    }

    /// <summary>
    /// 翻滚触发（原 GetShift 主体）：硬控锁 / 内置冷却 / 连续翻滚 / 大招演出守卫。
    /// ★ 连续翻滚口径（修复「翻滚后必须走两步才能再滚」）：
    ///   · 翻滚**承诺帧**内（isDodging 且 125f 未到）：本段不可被打断，只记预输入（在 125f 解锁处消费）；
    ///   · 125f 之后（rollCanAct，翻滚强控已解除）：**直接再滚一次**（Roll ↔ RollChain 交替 + 混合过渡），
    ///     不再要求玩家先用走位/攻击把翻滚取消掉（旧实现 125f 后的 Shift 只写 buffer 不读 = 输入被吞）。
    /// </summary>
    private void TryDodge()
    {
        // 突刺全段强控（2026-10-23）：突刺本身不可被任何动画打断，闪避输入直接拒绝。
        if (skillComp != null && skillComp.IsSkillActive)
        {
            DodgeProbe("REJECT skill");
            return;
        }

        // 受击强力控制：受击动画（含淡出）播完前拒绝闪避——任何操作都不能取消受击。
        if (hurtComp != null && hurtComp.IsStunned)
        {
            DodgeProbe("REJECT hurt-stun");
            return;
        }

        // 破防 / 招架反应（DisableControl+ 硬控）：拒绝翻滚。
        // ⚠ 不含翻滚自己的 125f 强力控制锁——那把锁是连滚的闸门（见下方 isDodging 分支），不是硬控。
        if (guard != null && guard.IsHardControlLocked) return;

        if (Time.time < nextDodgeTime)
        {
            DodgeProbe("REJECT cooldown remain=" + (nextDodgeTime - Time.time).ToString("0.00"));
            return;
        }

        // 已经在翻滚
        if (isDodging)
        {
            if (rollCanAct)
            {
                // 125f 已过 = 本段翻滚的承诺窗口结束 ⇒ 连续翻滚（Roll/RollChain 交替，带混合，见 PickRollDestination）
                StartDodge(true);
                return;
            }
            // 125f 之前 = 承诺帧：不打断本段，只记预输入（到 125f 解锁时由 OnRollControlLockEnd 消费）
            isInputBuffered = true;
            inputBufferedStartTime = Time.time;
            return;
        }

        // 大招演出期间不接受闪避：闪避会解除攻击锁并 CrossFade 打断编排，
        // 而演出要求玩家位置严格等于走位点（残影就是本体经过之处的留痕）。
        if (ultimateComp != null && ultimateComp.IsUltimateActive) return;

        StartDodge(false);
    }

    /// <summary>
    /// 闪避探针（临时）：记录起闪/结束/拒绝时刻，定位连闪卡点。ProbeLogs/dodge_probe_log.txt
    /// </summary>
    private void DodgeProbe(string msg)
    {
        try
        {
            string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
            string dir = System.IO.Path.Combine(root, "ProbeLogs");
            System.IO.Directory.CreateDirectory(dir);
            System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "dodge_probe_log.txt"),
                "t=" + Time.time.ToString("0.000") + " " + msg + System.Environment.NewLine);
        }
        catch (System.Exception) { }
    }
    
    private void CheckInputBufferTimeout()
    {
        if(isInputBuffered && Time.time >= inputBufferedStartTime + inputBufferedDuration) 
            isInputBuffered = false;
    }

    /// <summary>
    /// 本次翻滚要进的动画状态：Roll / RollChain 交替。
    /// Animator.CrossFade 到「正在播的同一状态」不会重播（本项目实测两次），而 Play(0) 硬重启没有混合
    /// ⇒ 连滚会硬切、看着突兀。两个状态播同一切片，交替进入后每次都是「进另一个状态」
    /// ⇒ 既从头播、又走一次真正的混合过渡。
    /// </summary>
    private string PickRollDestination()
    {
        var cur = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        var next = animator.GetNextAnimatorStateInfo(0).shortNameHash;
        // 当前或即将是 Roll ⇒ 进 RollChain；否则（含 RollChain 当前）⇒ 进 Roll。
        return (cur == rollStateHash || next == rollStateHash) ? RollChainStateName : RollStateName;
    }

    /// <summary>
    /// 进入一段翻滚动画：Roll / RollChain 交替选状态，并把它记为本段「现役」状态
    /// （<see cref="activeRollStateHash"/>）—— 过渡期间 <c>GetCurrentAnimatorStateInfo</c> 报的是
    /// 被淡出的旧状态，只有现役状态才能用来判定「本段播完没有」。
    /// </summary>
    private void EnterRollAnimation(bool chainRoll)
    {
        string dest = PickRollDestination();
        activeRollStateHash = Animator.StringToHash(dest);
        rollEntryRetries = 0;
        PlayRollState(dest, chainRoll ? rollChainFade : rollEnterFade);
    }

    /// <summary>
    /// 起滚/补切统一入口：优先 CrossFade（保留混合手感）。
    /// ⚠ 2026-10-23：Animator 正处在过渡中时，这次 CrossFade **可能被 Unity 丢掉**（实机证据：
    /// RollChain 收尾的 CrossFade 还在飞时点 Shift，CrossFade 没生效，脚本却已上锁 ⇒ 走路动画原地不动）。
    /// 这里**不再**在过渡中一律硬切（那会牺牲连滚的混合手感），改由 <see cref="CheckRollFinished"/>
    /// 里的「入场校验」逐帧兜底：超过 rollEntryGrace 还没进翻滚状态 ⇒ 补切 → 硬切 Play。
    /// </summary>
    private void PlayRollState(string dest, float fade)
    {
        animator.CrossFadeInFixedTime(dest, fade, 0, 0f);
    }

    /// <param name="chainRoll">
    /// true = 「125f 之后的连续翻滚」：只影响混合时长（<see cref="rollChainFade"/> 比
    /// <see cref="rollEnterFade"/> 略长），起点状态由 <see cref="PickRollDestination"/> 交替决定。
    /// </param>
    private void StartDodge(bool chainRoll)
    {
        // 体力不足时不能闪避
        if (stamina != null && !stamina.ConsumeStamina(dodgeStaminaCost))
        {
            isInputBuffered = false;   // 起不来就别留预输入，免得解锁那一刻空转一次
            return;
        }

        // 攻击被闪避打断：解除攻击锁（不碰受击锁——受击中不能闪避）
        movementProvider.SetAttackLock(false);

        // 闪避取消格挡：只放锁；动画由本组件下面那次脚本 CrossFade 接管（格挡侧不切动画避免打架）
        if (guard != null) guard.NotifyDodge();

        var attackReset = GetComponent<IAttackReset>();
        attackReset.ResetAttack();
        attackReset.ClearAttackBuffer();

        // 突刺被闪避取消：立即收尾标记并切回 Locomotion（Skill 没有 isDodging 出边，
        // 不手动切出则闪避过渡要等突刺动画自动播完才生效）
        var skill = GetComponent<PlayerSkill>();
        if (skill != null) skill.CancelSkill(true);
        
        // ★ 翻滚朝向（需求 2/3）：有方向键 → 瞬间转头到该方向（翻滚沿玩家 forward 播放 ⇒ 朝该方向翻滚，
        //   落地面向保持为设定方向）；无方向键 → 保持当前朝向，向前翻滚。
        if (movementProvider != null && movementProvider.IfMove())
        {
            Vector3 rollDir = movementProvider.GetMoveDirection();
            rollDir.y = 0f;
            if (rollDir.sqrMagnitude > 1e-4f)
                transform.rotation = Quaternion.LookRotation(rollDir.normalized, Vector3.up);
        }

        isDodging = true;
        animator.SetBool(dodgeHash, isDodging);

        // 翻滚 whoosh（地面翻滚，无腾空 ⇒ 按音效方案 v3 不做落地音）
        var rollAudio = Script.Audio.AudioManager.Get();
        if (rollAudio != null) rollAudio.PlayDodge();

        // ★ 翻滚动画由脚本直接驱动（Player.controller 的 AnyState→Roll 已 Mute，见 PickRollDestination）：
        //   · 起点取 Roll / RollChain 里「当前不是它」的那个 ⇒ 每次真的从头播 + 带混合过渡；
        //   · 于是连滚不再硬切，走位取消翻滚后也能立刻平滑接上下一次（不再被 AnyState 的
        //     「过渡进行中不可打断」卡出 ≈1s 的僵直）。
        EnterRollAnimation(chainRoll);

        SetSprinting(false);   // 翻滚取消疾跑（是否进入疾跑由 Shift 长按判定决定）
        // 无敌帧 + 强力控制：按下 Shift 的瞬间起（切片上也有同名动画事件，此处先兜底开，两者幂等）
        dodgeStartTime = Time.time;
        rollCanAct = false;         // 本次翻滚重新上锁（125f 事件再放开）
        rollStateSeenPlaying = false; // 本段翻滚尚未观察到状态在播
        rollEntryRetries = 0;         // 本段入场校验重新计数（见 CheckRollFinished）
        OnRollInvincibleStart();
        OnRollControlLockStart();
        // 冷却从「起滚时刻（切片 0 帧）」开始计 ⇒ 冷却覆盖整段翻滚；0 = 不设冷却。
        //   连续翻滚的另一道闸门是翻滚自己的 125f 强控窗口（rollCanAct 之前不许重入），两者取较晚者。
        //   （原 dodgeCooldown 与 rollCooldown 职责重叠、语义冲突，已退役 dodgeCooldown）
        nextDodgeTime = Time.time + rollCooldown;
        DodgeProbe("START cooldown=" + rollCooldown.ToString("0.00") + " stamina=" + (stamina != null ? stamina.ToString() : "null"));
    }

    // 闪避动画结束调用
    public void OnDodgeEnd()
    {
        EndRoll();
    }

    /// <summary>
    /// 结束翻滚（幂等）。**这是「恢复行动权」的唯一开关**：
    /// 只解强力控制是不够的——PlayerMove 第 119 行 <c>if (IsDodging) return;</c>、
    /// PlayerSkill/PlayerExecution/格挡入口都以 <c>IsDodging</c> 为门槛，
    /// 且 Animator 出边 <c>Roll → Locomotion</c> 的条件也是 <c>isDodging == false</c>。
    /// 所以必须把 isDodging 也清掉，否则「125f 解了锁却仍动不了、攻击也切不出动画」。
    /// </summary>
    private void EndRoll()
    {
        isInputBuffered = false;
        isDodging = false;
        animator.SetBool(dodgeHash, false);
        rollCanAct = false;
        // RollChain 在 Animator 里没有出边（脚本专用连滚状态）⇒ 由脚本切回 Locomotion；
        // Roll 仍走它自己的 isDodging==false 出边（0.365s），行为不变。
        if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash == rollChainStateHash
            || animator.GetNextAnimatorStateInfo(0).shortNameHash == rollChainStateHash)
        {
            lastRollExitTime = Time.time;   // 记一下：EnsureRollChainExit 别再同帧重复 CrossFade
            animator.CrossFadeInFixedTime("Locomotion", rollChainExitFade, 0, 0f);
        }
        OnRollInvincibleEnd();                              // 恢复受击盒（防残留无敌）
        OnRollControlLockEnd();                             // 解除强力控制（防残留锁死）
        if (longPress && shiftHeld) SetSprinting(true);     // 长按 Shift ⇒ 滚完接疾跑
        DodgeProbe("END");
        // 内置冷却已在 StartDodge 计时（rollCooldown，从起滚 0 帧起算），此处不追加
    }

    /// <summary>
    /// 无敌帧推进：按下 Shift 起算，到 <see cref="rollInvincibleEndFrame"/> 帧为止全程无敌；
    /// 之后到动画结束为后摇窗口（恢复受击盒、可被命中）。
    /// 用 Time.time（受 timeScale 影响的动画时间）⇒ 卡肉/慢放期间无敌帧与动画同步延长。
    /// </summary>
    private void UpdateInvincibility()
    {
        if (!isDodging) return;
        // 兜底计时必须按「实际播放速度」换算：状态 speed=1.3 时，切片第 120 帧的真实时刻 = (120/120)/1.3
        // ⚠ 2026-10-23：不再读 animator.GetCurrentAnimatorStateInfo(0).speed —— 那个值在「动画没起来」时
        //   是 Locomotion 的 1.0，会把 125f 的解锁时刻拉长到 1.04s（实机卡死就是这么被量出来的）。
        //   改用配置值 rollStateSpeed（= Animator 里 Roll/RollChain 的 m_Speed），与动画当前状态解耦。
        float speed = Mathf.Max(0.01f, rollStateSpeed);
        // 无敌帧兜底（正常由切片 OnRollInvincibleEnd@120f 事件解除）
        if (hurtboxesDisabled && Time.time - dodgeStartTime >= rollInvincibleEndFrame / Mathf.Max(rollFrameRate, 1f) / speed)
            SetHurtboxEnabled(true);
        // 强力控制兜底（正常由切片 OnRollControlLockEnd@125f 事件解除）
        if (controlLocked && Time.time - dodgeStartTime >= rollControlEndFrame / Mathf.Max(rollFrameRate, 1f) / speed)
            OnRollControlLockEnd();
    }

    // ===== 动画事件回调（切片 SelectedAnimation/Player/GhostSamurai_APose_Dodge_F_Root.anim）=====

    /// <summary>【动画事件·动画开头】无敌帧开始：禁用玩家所有 Hurtbox 层碰撞体。</summary>
    public void OnRollInvincibleStart()
    {
        if (!isDodging) return;
        SetHurtboxEnabled(false);
    }

    /// <summary>【动画事件·120f】无敌帧结束：恢复受击盒（之后到动画结束为可被命中窗口）。</summary>
    public void OnRollInvincibleEnd()
    {
        if (!hurtboxesDisabled) return;
        SetHurtboxEnabled(true);
    }

    /// <summary>【动画事件·动画开头】强力控制开始：禁移动/攻击/技能/大招/闪避（独立锁，不影响破防）。</summary>
    public void OnRollControlLockStart()
    {
        if (controlLocked) return;
        controlLocked = true;
        if (guard != null) guard.SetRollControlLock(true);
        DodgeProbe("CONTROL LOCK ON");
    }

    /// <summary>【动画事件·125f】强力控制解除：125f 起玩家可自由行动；
    /// 同时消费 125f 前记下的翻滚预输入（连续翻滚：立刻再滚一次，Roll/RollChain 交替 + 混合过渡）。</summary>
    public void OnRollControlLockEnd()
    {
        if (controlLocked)
        {
            controlLocked = false;
            if (guard != null) guard.SetRollControlLock(false);
            DodgeProbe("CONTROL LOCK OFF");
        }
        // ★ 125f = 自由行动点：解锁之外还必须结束「翻滚状态本身」，否则 isDodging 仍为真到动画结束：
        //   PlayerMove 直接 return（动不了）、攻击/技能切不出动画（Roll→Locomotion 的出边条件不满足）。
        rollCanAct = true;   // ★备选方案：125f 只解锁（解强力控制 + 放开行动权），动画继续播完 160f；
                             //   玩家真正输入时才由 UpdateRollCancel() 切出

        // ★ 预输入消费：125f 之前按下的翻滚（承诺帧内只写不读）在此刻立即生效 = 连续翻滚。
        //   （EndRoll 里也会调本方法，但那里 isDodging 已是 false ⇒ 不会触发。）
        if (isDodging && isInputBuffered
            && Time.time >= nextDodgeTime
            && (guard == null || !guard.IsHardControlLocked))
        {
            isInputBuffered = false;
            StartDodge(true);
        }
    }

    /// <summary>
    /// 125f 之后的「输入中断」：动画继续播完（160f），**只有玩家真正输入**才切出翻滚。
    /// 任一输入发生 ⇒ EndRoll()（清 isDodging ⇒ Animator 走 Roll→Locomotion ⇒ 攻击/技能动画可播）。
    /// </summary>
    private void UpdateRollCancel()
    {
        if (!isDodging || !rollCanAct) return;
        string reason =
            (movementProvider != null && movementProvider.IfMove()) ? "移动"
            : (attackComp != null && attackComp.IsAttacking) ? "攻击"
            : (skillComp != null && skillComp.IsSkillActive) ? "技能"
            : (ultimateComp != null && ultimateComp.IsUltimateActive) ? "绝招"
            : (guard != null && guard.IsGuardActive) ? "格挡"
            : null;
        if (reason == null) return;
        DodgeProbe("CANCEL BY " + reason);
        EndRoll();
    }

    /// <summary>翻滚无敌：玩家层级内所有 Hurtbox 层碰撞体禁用/恢复（与 <c>PlayerUltimateSkill</c> 大招无敌同一口径）。</summary>
    private void SetHurtboxEnabled(bool enabled)
    {
        if (hurtLayer < 0) hurtLayer = LayerMask.NameToLayer("Hurtbox");
        if (hurtLayer < 0) return;
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            if (col.gameObject.layer == hurtLayer) col.enabled = enabled;
        }
        hurtboxesDisabled = !enabled;
    }

    /// <summary>
    /// 根运动接管（**保留 root motion**，仅缩放翻滚距离 —— 需求 5）：
    ///   · 翻滚期：位移 = 素材 root motion 位移 × <see cref="rollDistanceScale"/>，走 CharacterController ⇒ 带碰撞；
    ///     不套用 root deltaRotation —— 朝向由 StartDodge 的瞬间转头设定并保持（需求 3「翻滚保持翻滚后朝向」）。
    ///   · 突刺（E）期：**整段不应用 root motion** —— 位移/朝向都由 PlayerSkill 独占（它的前冲带穿体停位），
    ///     否则 clip 自带位移会叠在被夹断的前冲之上，把玩家推过 BOSS 很远。
    ///   · 其余期：逐字复刻 Unity 默认根运动行为，保证移动/攻击/受击等状态手感不变。
    /// ⚠ 一旦定义 OnAnimatorMove，Unity 不再自动应用根运动 ⇒ 所有状态都必须在此处理（本方法已覆盖）。
    /// </summary>
    private void OnAnimatorMove()
    {
        if (animator == null) return;
        if (isDodging && controller != null)
        {
            controller.Move(animator.deltaPosition * rollDistanceScale);
        }
        else if (skillComp != null && skillComp.IsSkillActive)
        {
            // ★ 突刺（E）期间不应用 clip 自带 root motion：位移 100% 交给 PlayerSkill 的前冲
            //   （它在伤害窗内推进，并按"穿过 BOSS 就停在身后 skillStopBehindBoss 米"夹断/钉位）。
            //   实测（确定性装置，2026-10-15）：SPAttack02 并未全烘焙——前摇白滑 3.87m、伤害窗内再叠 1.17m，
            //   整段 12.39m（8m 前冲 + 5.03m 根运动）⇒ 贴着 BOSS 按 E 照样飞出去很远（用户报的 BUG）。
            //   朝向同样不接管：突刺朝向由 PlayerSkill.AimSkill 独占（否则这里的 deltaRotation 会顶掉瞄准）。
            //   与 PlayerSkill.TrySkill 里 applyRootMotion=false 的意图一致：突刺位移只认那条被夹断的直线。
        }
        else
        {
            transform.position += animator.deltaPosition;
            transform.rotation *= animator.deltaRotation;
        }
    }
}
