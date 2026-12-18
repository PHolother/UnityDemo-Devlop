using UnityEngine;
using Script.Base.Hitbox;

/// <summary>
/// GreatSword Boss 连段动画事件接收器。
/// 每个攻击动画在“伤害帧刚结束”的位置都打了一个 RequestNextAttack 事件，
/// 本方法把事件传来的 index 写入 Animator 的 AttackIndex 参数，
/// 由状态机的 Equals 条件驱动过渡，实现“后摇取消 → 立刻接下一招前摇”。
/// 伤害帧由动画事件 OnDamageStart/OnDamageEnd 驱动武器 hitbox 开关。
/// </summary>
public class GreatSwordComboEvents : MonoBehaviour
{
    private Animator animator;
    private int attackIndexHash;
    private int doSpikeHash;
    private int doTurnBackHash;
    private int jumpSpAttack2Hash;   // 上挑+空中下劈：两段音效（上挑 Swing / 下劈 GroundSlam）
    private int focusAttack02Hash;
    private int focusAttack08Hash;
    private int comboThirdHash;
    private int comboFourthHash;
    private int whirlStartHash;
    private int whirlLoopHash;
    private int whirlEndHash;

    private HitboxController hitbox;
    private BossAIController bossAI;   // 攻击期强力瞄准收口用（伤害帧一到就锁朝向）

    // ===== 大剑音效分派（2026-10-22 用户口径） =====
    // 两条 BOSS 挥砍音：BossSalm = 带砸地；BossAttackNoGround = 通用挥舞（不砸地）。
    // 普通 combo 只有第四段（Combo1_Attack08）不砸地；前三段 Combo1_Attack01/02/03 都用 BossSalm。
    // Jump_SpAttack2 分两段：第一段上挑/腾空用 Swing，第二段空中下劈用 GroundSlam（见 CueForWindow）。
    // FocusR_Attack08 = 蓄力后的下一段，走无砸地 Swing；旋风 / 突刺 / 上挑 / 双上挑也走 Swing。
    [Header("大剑音效分派")]
    [Tooltip("状态名 → 音效类型。留空则用内置默认表：" +
             "Jump_Sweep / FocusR_Attack02 / TurnBackExecution2 / CounterAttack / Combo1_Attack01/02/03 → GroundSlam；" +
             "FocusR_Attack08 / Combo1_Attack08 / Whirl_* / SpikeAttack11 / Pick&Slashx2 → Swing；" +
             "Jump_SpAttack2 第一段 Swing、第二段 GroundSlam（代码内特殊处理）")]
    [SerializeField] private BossSwingSfxRule[] swingSfxRules;

    [Header("主冲击峰值对齐（2026-10-22）")]
    [Tooltip("GroundSlam（BossSalm 砸地）主冲击峰值时长（秒）：起播 = 伤害窗结束 − 本值×动画倍速，" +
             "让“砸地”那一下正好落在伤害窗结束。默认 0.26s（BossSalm 峰值实测）")]
    [SerializeField] private float groundSlamImpactLead = 0.26f;
    [Tooltip("Swing（BossAttackNoGround 无砸地）主冲击峰值时长（秒）：突刺/旋风/普通挥砍用，" +
             "默认 0.10s（BossAttackNoGround 峰值实测）")]
    [SerializeField] private float swingImpactLead = 0.10f;
    [Tooltip("FocusAttack（BossFocusAttack）主冲击峰值时长（秒），当前暂无状态使用")]
    [SerializeField] private float focusImpactLead = 0.20f;
    [Tooltip("FocusR_Attack02/08 音效峰值对准 OnDamageStart（伤害窗开始/接触），不再按 OnDamageEnd；" +
             "用户 2026-10-22 反馈 Focus 蓄力攻击与派生音效都偏晚")]
    [SerializeField] private bool focusSoundAlignToDamageStart = true;
    [Tooltip("普通 combo 第三段（Combo1_Attack03）额外提前量（秒）；用户反馈只有极轻微延后")]
    [SerializeField] private float comboThirdSfxAdvance = 0.05f;
    [Tooltip("普通 combo 第四段（Combo1_Attack08）峰值对准 OnDamageStart；用户反馈有较大延后")]
    [SerializeField] private bool comboFourthAlignToDamageStart = true;
    [Tooltip("钢铁旋风 Start/Loop/End 峰值对准 OnDamageStart；Whirl_Loop 每圈重播一次无砸地音")]
    [SerializeField] private bool whirlSoundAlignToDamageStart = true;

    [System.Serializable]
    public class BossSwingSfxRule
    {
        [Tooltip("Animator 状态 short name（如 Combo1_Attack01）")]
        public string stateName;
        [Tooltip("该状态命中时播什么")]
        public Script.Audio.BossSwingCue cue;
    }

    private int[] swingRuleHashes;
    private Script.Audio.BossSwingCue[] swingRuleCues;

    private void BuildSwingRules()
    {
        if (swingSfxRules == null || swingSfxRules.Length == 0)
        {
            swingSfxRules = new BossSwingSfxRule[]
            {
                // —— 砸地（下砸类）——
                //    跳劈下砸 Jump_Sweep / 蓄力下砸 FocusR_Attack02 / 回身斩 TurnBackExecution2 /
                //    防御反击 CounterAttack / 普通 combo 前三段 Combo1_Attack01/02/03（2026-10-22 用户口径）
                MakeSwingRule("Jump_Sweep", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("FocusR_Attack02", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("TurnBackExecution2", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("CounterAttack", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("Combo1_Attack01", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("Combo1_Attack02", Script.Audio.BossSwingCue.GroundSlam),
                MakeSwingRule("Combo1_Attack03", Script.Audio.BossSwingCue.GroundSlam),
                // —— 通用挥舞（不砸地）：combo 第四段 / 旋风 / 突刺 / 上挑 / 双上挑 ——
                //    FocusR_Attack08 = 蓄力攻击结束后的下一段（用户 2026-10-22：走无砸地版）
                MakeSwingRule("FocusR_Attack08", Script.Audio.BossSwingCue.Swing),
                MakeSwingRule("Combo1_Attack08", Script.Audio.BossSwingCue.Swing),
                // Jump_SpAttack2 特殊：第一段上挑用 Swing（状态起手先播一声），
                // 第二段空中下劈用 GroundSlam（见 CueForWindow / PlayCueTailAlignedRoutine）
                MakeSwingRule("Jump_SpAttack2", Script.Audio.BossSwingCue.Swing),
                // —— 通用巨剑挥舞（不砸地）——
                MakeSwingRule("Whirl_Start", Script.Audio.BossSwingCue.Swing),
                MakeSwingRule("Whirl_Loop", Script.Audio.BossSwingCue.Swing),
                MakeSwingRule("Whirl_End", Script.Audio.BossSwingCue.Swing),
                MakeSwingRule("SpikeAttack11", Script.Audio.BossSwingCue.Swing),
                MakeSwingRule("Pick&Slashx2", Script.Audio.BossSwingCue.Swing),
            };
        }
        swingRuleHashes = new int[swingSfxRules.Length];
        swingRuleCues = new Script.Audio.BossSwingCue[swingSfxRules.Length];
        for (int i = 0; i < swingSfxRules.Length; i++)
        {
            swingRuleHashes[i] = Animator.StringToHash(swingSfxRules[i].stateName);
            swingRuleCues[i] = swingSfxRules[i].cue;
        }
    }

    private static BossSwingSfxRule MakeSwingRule(string state, Script.Audio.BossSwingCue cue)
    {
        var r = new BossSwingSfxRule();
        r.stateName = state;
        r.cue = cue;
        return r;
    }

    /// <summary>按当前状态（过渡中再看目标状态）解析该出什么音；没配置的状态 = 不出声。</summary>
    private Script.Audio.BossSwingCue ResolveSwingCue()
    {
        if (animator == null || swingRuleHashes == null) return Script.Audio.BossSwingCue.None;
        var cue = CueForState(animator.GetCurrentAnimatorStateInfo(0).shortNameHash);
        if (cue == Script.Audio.BossSwingCue.None && animator.IsInTransition(0))
            cue = CueForState(animator.GetNextAnimatorStateInfo(0).shortNameHash);
        return cue;
    }

    private Script.Audio.BossSwingCue CueForState(int stateHash)
    {
        for (int i = 0; i < swingRuleHashes.Length; i++)
            if (swingRuleHashes[i] == stateHash) return swingRuleCues[i];
        return Script.Audio.BossSwingCue.None;
    }

    // ===== 招式音效：按「尾段完全覆盖」对齐驱动（2026-10-20 用户口径）=====
    // 规则：每个招式只放一声，**音效结束的瞬间 = 该招最后一个 OnDamageEnd 的瞬间**。
    //   音效比伤害窗短 ⇒ 顺延起播（前段静音），尾段完整覆盖到判定结束；
    //   音效比伤害窗长 ⇒ 从动作开始就播（delay 夹到 0）。
    //   为什么不用「动画开始就播」：那会让砸地/重击的声音早于落点，听感对不上（用户明确纠正）。
    private int lastStateHash;
    private Coroutine cueRoutine;

    private void Update()
    {
        if (animator == null) return;
        // 过渡中看目标状态：过渡开始 = 下一个动作已经在播
        int h = animator.IsInTransition(0)
            ? animator.GetNextAnimatorStateInfo(0).shortNameHash
            : animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (h == lastStateHash) return;
        lastStateHash = h;
        OnBossStateEntered(h);
    }

    private void OnBossStateEntered(int stateHash)
    {
        if (cueRoutine != null) { StopCoroutine(cueRoutine); cueRoutine = null; }
        var cue = CueForState(stateHash);
        if (cue == Script.Audio.BossSwingCue.None) return;
        var audio = Script.Audio.AudioManager.Get();
        if (audio == null) return;
        cueRoutine = StartCoroutine(PlayCueTailAlignedRoutine(audio, stateHash, cue));
    }

    /// <summary>
    /// 尾段对齐：把音效延后到「伤害帧结束时刻 − 音效长度」再播，
    /// BOSS 音效按「主冲击峰值 = 伤害窗结束」对齐（2026-10-22 用户口径）：
    /// 旧版用整条音效长度反推，导致 SpikeAttack11 这类“峰值在音效开头、尾巴很轻”的音效
    /// 比突刺命中早约 0.8s 响完；现在用每种音效的主冲击峰值时长反推，让砸地/突刺那一下
    /// 正好落在伤害窗结束，尾巴自然向后延伸。
    /// 用 Time.deltaTime 计时 ⇒ 卡肉/慢放时音效跟着动作一起等，不会跑在动作前面。
    /// </summary>
    private System.Collections.IEnumerator PlayCueTailAlignedRoutine(Script.Audio.AudioManager audio, int stateHash, Script.Audio.BossSwingCue cue)
    {
        // 等过渡结束，才能读到目标状态自己的 clip / speed
        while (animator != null && animator.IsInTransition(0)) yield return null;
        if (animator == null) { cueRoutine = null; yield break; }
        var st = animator.GetCurrentAnimatorStateInfo(0);
        if (st.shortNameHash != stateHash) { cueRoutine = null; yield break; }

        // Jump_SpAttack2 特殊：第一段上挑（腾空）先来一声无砸地 Swing；
        // 第二段空中下劈的伤害窗再按 GroundSlam（BossSalm）对齐。
        bool jumpSpAttack2 = stateHash == jumpSpAttack2Hash;
        if (jumpSpAttack2) audio.PlayBossSwingCue(Script.Audio.BossSwingCue.Swing);

        // 从 clip 自带事件里取所有 OnDamageEnd / OnDamageStart（clip 时间），按时间排序。
        // 多伤害窗招式（Pick&Slashx2 = 0.40 / 0.79）每个窗一声；单窗招式仍一声。
        var damageEnds = new System.Collections.Generic.List<float>();
        var damageStarts = new System.Collections.Generic.List<float>();
        var infos = animator.GetCurrentAnimatorClipInfo(0);
        if (infos != null && infos.Length > 0 && infos[0].clip != null)
        {
            AnimationEvent[] evs = infos[0].clip.events;
            for (int i = 0; i < evs.Length; i++)
            {
                if (evs[i].functionName == "OnDamageEnd") damageEnds.Add(evs[i].time);
                else if (evs[i].functionName == "OnDamageStart") damageStarts.Add(evs[i].time);
            }
            damageEnds.Sort();
            damageStarts.Sort();
        }
        if (damageEnds.Count == 0) damageEnds.Add(0f); // 没有事件：按动作开始一声（兜底）

        // FocusR_Attack02/08：用户反馈音效偏晚。这两招的伤害窗很长（窗户开始≈接触，
        // 窗户结束≈收招），所以峰值改为对准 OnDamageStart。
        bool alignToStart = focusSoundAlignToDamageStart &&
            (stateHash == focusAttack02Hash || stateHash == focusAttack08Hash);
        // 普通 combo 第四段：延后较大，改按伤害窗开始对齐。
        if (comboFourthAlignToDamageStart && stateHash == comboFourthHash) alignToStart = true;
        // 钢铁旋风三段：伤害窗从 0.008 就开始，按开始对齐；Whirl_Loop 每圈还会重播。
        if (whirlSoundAlignToDamageStart &&
            (stateHash == whirlStartHash || stateHash == whirlLoopHash || stateHash == whirlEndHash))
            alignToStart = true;
        // 普通 combo 第三段：只有极轻微延后，保留 OnDamageEnd 锚点，额外提前一点。
        float extraAdvance = stateHash == comboThirdHash ? Mathf.Max(0f, comboThirdSfxAdvance) : 0f;

        // AnimatorStateInfo.length 是状态时长（已含 state.speed，例如 Pick&Slashx2 的
        // clip 3.433s / speed0.6 = 5.722s）；乘回 cur.speed 才是 clip 时间。
        // 每个伤害窗在 clip 时间轴上判断：
        //   主冲击峰值对应的 clip 时间 = impactLead × 实际倍速（state.speed × Animator.speed）；
        //   目标起播 clip 时间 = 该窗锚点 − 该值（夹到 0）。
        for (int w = 0; w < damageEnds.Count; w++)
        {
            float anchorClipTime = (alignToStart && w < damageStarts.Count)
                ? damageStarts[w] : damageEnds[w];
            // Jump_SpAttack2 的伤害窗是空中下劈：用 GroundSlam；其它状态用规则 cue。
            var windowCue = jumpSpAttack2 ? Script.Audio.BossSwingCue.GroundSlam : cue;
            float impactLead = Mathf.Max(0.02f, CueImpactLead(windowCue));
            while (true)
            {
                if (animator == null) { cueRoutine = null; yield break; }
                var cur = animator.GetCurrentAnimatorStateInfo(0);
                if (cur.shortNameHash != stateHash) { cueRoutine = null; yield break; }

                float actualSpeed = Mathf.Max(0.0001f, cur.speed * Mathf.Max(0f, animator.speed));
                if (animator.speed <= 0.0001f) { yield return null; continue; } // 卡肉冻结：等动画恢复

                float currentClipTime = cur.length * cur.speed * Mathf.Clamp01(cur.normalizedTime);
                float targetClipTime = Mathf.Max(0f, anchorClipTime - (impactLead + extraAdvance) * actualSpeed);
                if (currentClipTime >= targetClipTime) break;
                yield return null;
            }

            if (animator == null || animator.GetCurrentAnimatorStateInfo(0).shortNameHash != stateHash)
            {
                cueRoutine = null;
                yield break;
            }
            audio.PlayBossSwingCue(windowCue);
        }

        // 钢铁旋风 Loop：每个循环圈都算一段伤害，normalizedTime 的整数部分/回绕到 0 时重播一次。
        if (whirlSoundAlignToDamageStart && stateHash == whirlLoopHash)
        {
            float prevNorm = animator != null ? animator.GetCurrentAnimatorStateInfo(0).normalizedTime : 0f;
            while (true)
            {
                if (animator == null) break;
                var cur = animator.GetCurrentAnimatorStateInfo(0);
                if (cur.shortNameHash != stateHash) break;
                float nt = cur.normalizedTime;
                bool wrapped = nt < prevNorm - 0.5f ||
                               Mathf.FloorToInt(nt) > Mathf.FloorToInt(prevNorm);
                if (wrapped) audio.PlayBossSwingCue(Script.Audio.BossSwingCue.Swing);
                prevNorm = nt;
                yield return null;
            }
        }

        cueRoutine = null;
    }

    /// <summary>每种 BOSS 音效的「主冲击峰值」时长（秒），用于把峰值对准伤害窗结束。</summary>
    private float CueImpactLead(Script.Audio.BossSwingCue cue)
    {
        switch (cue)
        {
            case Script.Audio.BossSwingCue.GroundSlam: return Mathf.Max(0.02f, groundSlamImpactLead);
            case Script.Audio.BossSwingCue.Swing: return Mathf.Max(0.02f, swingImpactLead);
            case Script.Audio.BossSwingCue.FocusAttack: return Mathf.Max(0.02f, focusImpactLead);
            default: return 0.10f;
        }
    }

    private void Awake()
    {
        animator = GetComponent<Animator>();
        bossAI = GetComponent<BossAIController>();
        attackIndexHash = Animator.StringToHash("AttackIndex");
        doSpikeHash = Animator.StringToHash("doSpike");
        doTurnBackHash = Animator.StringToHash("doTurnBack");
        jumpSpAttack2Hash = Animator.StringToHash("Jump_SpAttack2");
        focusAttack02Hash = Animator.StringToHash("FocusR_Attack02");
        focusAttack08Hash = Animator.StringToHash("FocusR_Attack08");
        comboThirdHash = Animator.StringToHash("Combo1_Attack03");
        comboFourthHash = Animator.StringToHash("Combo1_Attack08");
        whirlStartHash = Animator.StringToHash("Whirl_Start");
        whirlLoopHash = Animator.StringToHash("Whirl_Loop");
        whirlEndHash = Animator.StringToHash("Whirl_End");

        // 武器 hitbox：剑模型下的 HitboxController。武器在骨骼深层
        // （root/pelvis/.../hand_r/Weapon_r/GreatSword_01），必须全局搜索。
        hitbox = GetComponentInChildren<HitboxController>(true);

        // 蓄力爆气：**在 Awake 就把组件建出来**（零接线）。它的 Update 每帧轮询蓄力状态，
        // 不依赖动画事件是否触发 —— 早先版本靠 OnChargePulse 懒创建，事件没来就整个组件都不存在。
        BossChargeWave.Ensure(gameObject);

        BuildSwingRules();   // 大剑音效分派表（空则用内置默认）
    }

    public void RequestNextAttack(int index)
    {
        if (animator != null)
        {
            animator.SetInteger(attackIndexHash, index);
        }
    }

    /// <summary>
    /// 触发突刺（Attack11）。由 BOSS 决策脚本在慢步窗口调用（距离/其它条件判断）。
    /// </summary>
    public void RequestSpike()
    {
        if (animator != null)
        {
            animator.SetTrigger(doSpikeHash);
        }
    }

    /// <summary>
    /// 触发突刺回身斩（Execution2）。由 BOSS 决策脚本在慢步窗口调用（距离/其它条件判断）。
    /// </summary>
    public void RequestTurnBack()
    {
        if (animator != null)
        {
            animator.SetTrigger(doTurnBackHash);
        }
    }

    /// <summary>
    /// 伤害帧开始：由动画事件调用，开启武器 hitbox 碰撞判定。
    /// </summary>
    public void OnDamageStart()
    {
        if (hitbox == null) hitbox = GetComponentInChildren<HitboxController>(true);
        if (hitbox != null) hitbox.EnableHitbox();

        // 攻击期强力瞄准收口：本招第一个伤害帧一到，立刻停止强瞄并锁死朝向
        //（之后伤害窗内不再有脚本转向；见 BossAIController.NotifyDamageFrameStarted）
        if (bossAI != null) bossAI.NotifyDamageFrameStarted();

        // 大剑音效已改到「动画开始」播放（见 Update/OnBossStateEntered），
        // 伤害帧这里不再出声——否则等于把声音又推回到挥砍中段。
    }

    /// <summary>
    /// 伤害帧结束：由动画事件调用，关闭武器 hitbox 碰撞判定。
    /// </summary>
    public void OnDamageEnd()
    {
        if (hitbox == null) hitbox = GetComponentInChildren<HitboxController>(true);
        if (hitbox != null) hitbox.DisableHitbox();

        // 多段招式（Pick&Slashx2 两段伤害窗）：窗口一关就重新开始强瞄，让下一段也对着玩家
        //（单段招不会重开，见 BossAIController.NotifyDamageWindowEnded 的名单）
        if (bossAI != null) bossAI.NotifyDamageWindowEnded();
    }

    private Script.Base.BattleAttribute.BossToughness toughness;

    /// <summary>
    /// 招式强韧度动画事件：嵌入 .anim 的 m_Events（与伤害帧同一做法）。
    /// 事件数值只当「开关」用（2026-10-23 用户口径，加成值本身在 BossToughness.chargeBonusToughness 里，默认 +2）：
    ///   value &gt; 1 = 进入蓄力 → 加 chargeBonusToughness（常驻 1+2=3：突刺也打不断；失衡 0+2=2：突刺可断）；
    ///   value &lt;= 1 = 释放段/归位 → 清加成（FocusR_Attack02 / Attack08 开头各一个 1）；其余招式不嵌事件=无加成。
    /// </summary>
    public void OnToughness(float value)
    {
        if (toughness == null) toughness = GetComponentInChildren<Script.Base.BattleAttribute.BossToughness>(true);
        if (toughness == null) return;
        if (value > 1f) toughness.ApplyChargeBonus();
        else toughness.ClearBonus();
    }

    /// <summary>
    /// 蓄力节奏点：由 FocusR_Start / FocusR_Loop 的动画事件调用（m_Events，与 OnToughness 同一做法）。
    /// Start 里 1 个事件 + Loop 里 1 个事件（Loop 播两圈 ⇒ 触发 2 次）= 共 3 波地波，
    /// 每波时长对齐 Loop 单圈 1.25s ⇒ 第 3 波恰在蓄力结束（3.333s）收尾、接挥砍。
    /// 事件驱动 ⇒ 改状态速度 / exit time / 被大招打断都自动跟上，不残波。
    /// </summary>
    public void OnChargePulse()
    {
        BossChargeWave wave = BossChargeWave.Ensure(gameObject);
        if (wave != null) wave.Pulse();
    }

    [Header("瞄准")]
    [Tooltip("瞄准转向时长（秒）：AimAtPlayer 触发后在此时间内平滑转向玩家，越小越快（0=瞬间硬切）")]
    [SerializeField] private float aimDuration = 0.08f;
    [Tooltip("强力瞄准角度阈值（度）：AimAtPlayer 触发瞬间，若与玩家夹角 ≤ 此值则强制精确对准\n（强瞄走平滑过渡 strongAimDuration），保证直线突进命中；夹角过大则回退普通平滑转向。\n默认45——只有动画里加了 AimAtPlayer 事件的招式才生效")]
    [SerializeField] private float strongAimAngle = 45f;
    [Tooltip("强力瞄准过渡时长（秒）：强瞄时在此时长内平滑转向玩家（当前 0.6s），\n替代瞬间硬转的突兀感")]
    [SerializeField] private float strongAimDuration = 0.6f;

    private Coroutine aimCoroutine;

    /// <summary>
    /// 停止瞄准协程并交还旋转抑制（BOSS 被打断受击时由 BossAIController.InterruptForHit 调用）：
    /// AimAtPlayerRoutine 无打断检查，不停的话受击动画期间会继续 Slerp 转向。
    /// </summary>
    public void StopAim()
    {
        if (aimCoroutine != null)
        {
            StopCoroutine(aimCoroutine);
            aimCoroutine = null;
        }
        var ai = GetComponent<BossAIController>();
        if (ai != null) ai.suppressAnimRotation = false;
    }

    /// <summary>
    /// 瞄准玩家：由动画事件调用（冲刺发起帧）。在 dur 内平滑快速转向玩家
    /// （一次性过程，非持续跟踪）。用于突刺/回身斩等直线突进技的"冲刺前对准"，
    /// 保证突进方向命中；平滑转向避免瞬间硬切的视觉突兀。
    /// </summary>
    /// <param name="duration">强瞄时长（秒）。&lt;=0 用全局 strongAimDuration；
    /// 动画事件可带 floatParameter 指定（如防御反击快速转身 0.2s）</param>
    public void AimAtPlayer(float duration = -1f)
    {
        if (aimCoroutine != null) StopCoroutine(aimCoroutine);
        aimCoroutine = StartCoroutine(AimAtPlayerRoutine(duration));
    }

    private System.Collections.IEnumerator AimAtPlayerRoutine(float customDuration)
    {
        var playerGo = GameObject.FindGameObjectWithTag("Player");
        if (playerGo == null) yield break;

        var ai = GetComponent<BossAIController>();

        // ===== 攻击期转向锁（红线：抬手即承诺）=====
        // 攻击一旦发动就不再改朝向：否则玩家看到抬手也无法判断挨打方向，躲避/招架都失去意义。
        // 瞄准的职责已前移到决策窗口与蓄力段（见 BossAIController.IsTrackingAllowed）。
        if (ai != null && ai.IsAttackYawLocked)
        {
            aimCoroutine = null;
            yield break;
        }

        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        fwd.Normalize();
        Vector3 toPlayer = playerGo.transform.position - transform.position;
        toPlayer.y = 0f;
        if (toPlayer.sqrMagnitude < 0.0001f) yield break;

        // 强力瞄准：与玩家夹角 ≤ strongAimAngle 时强制精确对准（无偏置）。
        float angleToPlayer = Vector3.Angle(fwd, toPlayer.normalized);
        bool isStrongAim = angleToPlayer <= strongAimAngle;
        // 时长：动画事件带 floatParameter 时用该值（如防御反击 0.2s 快速转身）；
        // 否则强瞄用 strongAimDuration、普通瞄用 aimDuration
        //（原来 aimDuration 是死字段，代码里从未被读取）。
        float dur = customDuration > 0f ? customDuration : (isStrongAim ? strongAimDuration : aimDuration);

        // 平滑期间抑制动画 root 旋转：动画自带 RootQ 旋转与脚本 Slerp 叠加会让转头
        // 远超 dur 时长且方向冲突（突兀）。抑制后 Slerp 独占转向，dur 严格生效。
        // 用所有权令牌：与 SpikeAimRoutine 同时跑时，只有最后持有者能解抑制（修互踩）。
        int suppressTok = ai != null ? ai.AcquireAnimRotationSuppress() : 0;

        Quaternion start = transform.rotation;
        if (dur <= 0f)
        {
            transform.rotation = Quaternion.LookRotation(toPlayer.normalized);
            if (isStrongAim && ai != null) ai.SyncSpikeLungeDir();
            if (ai != null) ai.ReleaseAnimRotationSuppress(suppressTok);
            aimCoroutine = null;
            yield break;
        }
        float t = 0f;
        while (t < dur)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / dur);
            // 逐帧重取玩家位置：原来是开场抓一次快照后【冻结目标点】转 0.6s，
            // 玩家横移 3~4m 后 BOSS 仍在转向"玩家曾经站的地方"——瞄空气的直接来源。
            if (playerGo != null)
            {
                Vector3 live = playerGo.transform.position - transform.position;
                live.y = 0f;
                if (live.sqrMagnitude > 0.0001f)
                {
                    Quaternion liveTarget = Quaternion.LookRotation(live.normalized);
                    // 平滑缓动（先快后慢）
                    transform.rotation = Quaternion.Slerp(start, liveTarget, 1f - (1f - k) * (1f - k));
                }
            }
            yield return null;
        }
        // 收尾补一次：停在"玩家当前位置"而不是开场快照
        if (playerGo != null)
        {
            Vector3 liveEnd = playerGo.transform.position - transform.position;
            liveEnd.y = 0f;
            if (liveEnd.sqrMagnitude > 0.0001f) transform.rotation = Quaternion.LookRotation(liveEnd.normalized);
        }
        if (isStrongAim && ai != null) ai.SyncSpikeLungeDir();
        if (ai != null) ai.ReleaseAnimRotationSuppress(suppressTok);
        aimCoroutine = null;
    }
}