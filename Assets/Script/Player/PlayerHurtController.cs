using System.Collections.Generic;
using Script.Base.BattleAttribute;
using Script.Base.Interface;
using Script.Base.Interface.Battle;
using UnityEngine;

/// <summary>
/// 玩家受击反馈：Health 掉血 → 播受击动画（Hurt_F/Hurt_B）+ 打断攻击/闪避 + 受击硬直。
/// 受击是**强力控制**，但控制只持续到受击动画的第 <see cref="hurtControlEndFrame"/> 帧（默认 100f / 全 140f）：
///   · 解除帧之前：禁一切操作（移动/转向/攻击/技能/闪避/格挡/大招/处决），任何操作都不能取消受击；
///   · 解除帧之后：立即交还控制（可行动），受击动画仍可继续播完——玩家一有输入就由控制器出边接续
///     （Speed→Locomotion 移动 / attacked→Attack01_1 普攻 / 其余动作脚本硬切），无输入则自然走 ExitTime 出边收招。
/// stunDuration 只是「最短硬直」，实际锁定 = max(stunDuration, 受击动画播到解除帧)。
/// 与「突刺 EnableControl 解锁但动画继续播」「翻滚 125f 解锁但动画继续播」同一口径：解锁 ≠ 动画结束。
/// 受击后短暂无敌帧，防止 BOSS 连段把玩家一套带走。
/// 掉血链路（HitboxController.OnHit → CombatHandler.HandleHit → Health.TakeDamage）
/// 完成后由 onHealthChanged 事件驱动本组件，不侵入现有战斗代码。
/// </summary>
public class PlayerHurtController : MonoBehaviour, IDamageImmune
{
    [Header("受击硬直最短时长（秒）：实际锁到受击动画播到解除帧")]
    [Tooltip("受击硬直**最短**时长（秒）。实际锁定 = max(本值, 受击动画播到解除帧 hurtControlEndFrame)：" +
             "解除帧之前是强力控制，任何操作（移动/攻击/技能/闪避/格挡/大招/处决）都不能取消受击")]
    [SerializeField] private float stunDuration = 0.5f;
    [Header("受击控制解除帧（相对受击片段起点）")]
    [Tooltip("受击强制控制的解除帧：受击动画播到这一帧就交还控制（移动/攻击/技能/闪避/格挡/大招/处决全部放行），" +
             "动画本身仍继续播完。Hurt_F / Hurt_B 素材均为 140 帧 @120fps ⇒ 100 = 片段第 100 帧 ≈ 0.833s。" +
             "要更早解锁就调小（如 80），要更晚就调大（140 = 播完）。配置位置：场景 Player → PlayerHurtController 组件")]
    [SerializeField] private float hurtControlEndFrame = 100f;
    [Tooltip("受击片段总帧数兜底：运行时按当前受击 clip 的 length×frameRate 自动换算（正常 = 140），" +
             "仅在读取不到 clip 时用本值换算解除阈值")]
    [SerializeField] private float hurtClipFramesFallback = 140f;
    [Header("受击无敌帧（秒）：受击结算起算，窗口内后续命中整次忽略")]
    [Tooltip("受击无敌帧时长（秒）：从本次受击结算的瞬间起算，窗口内 BOSS 后续命中整次忽略" +
             "（不扣血、不进受击硬直、不出卡肉/镜头/命中音、不加痛悟）。" +
             "与受击控制解除帧 hurtControlEndFrame 相互独立：0.8s < 100f/120fps≈0.833s。" +
             "配置位置：场景 Player → PlayerHurtController 组件")]
    [SerializeField] private float invincibleDuration = 0.8f;
    [Header("受击动画过渡时长（秒）")]
    [SerializeField] private float hurtFadeDuration = 0.08f;
    [Tooltip("受击动画最长兜底时长（秒）：受击强力控制依赖「Hurt_F/Hurt_B 是否还在播」判定，" +
             "此值仅作异常兜底——状态机卡在受击态超过此时长就强制解除硬直，避免永久锁死（不能行动）")]
    [SerializeField] private float hurtAnimationMaxDuration = 2.5f;
    [Header("调试：受击反馈正常但不扣血（测试受击表现用）")]
    [SerializeField] private bool debugInvulnerable = false;

    private Animator animator;
    private IMovementProvider movementProvider;
    private Health health;
    private PlayerGuardController guard; // 格挡侧通知：格挡失败退格挡 + 破防中被打兜底解锁

    private int hurtHash;
    private int hurtBackHash;
    private int speedHash;
    private float stunEndTime;
    private float invincibleEndTime;
    private bool hurtLockActive; // 受击锁是否激活（受击时 true，锁解除 false）
    private float lastHurtTriggerTime = -999f; // 最近一次 SetTrigger(hurt) 时间（探针 + 兜底用）
    private float hurtClipFrames;              // 受击片段总帧数（首次进入受击状态时按当前 clip 缓存）
    private int hurtClipFramesForHash;         // 上面的帧数对应的受击状态哈希（Hurt_F / Hurt_B 各一份）
    private readonly List<AnimatorClipInfo> hurtClipBuffer = new List<AnimatorClipInfo>(4); // 免 GC 取当前 clip
    private bool pendingFromBack; // CombatHandler 命中时暂存的正/背面受击方向（OnHealthChanged 触发时消费）
    private Script.Player.KatanaAnimationEvents katanaEvents; // 攻击动画事件转发（受击时关闭武器 hitbox）

    private static readonly int HurtCrossfadeHash = Animator.StringToHash("Hurt_F"); // 保留：探针对照用
    private static readonly int HurtBackStateHash = Animator.StringToHash("Hurt_B"); // 背面受击状态（移动锁兜底判定用）
    private static bool hurtProbe = true; // 受击链路探针开关（临时）

    private void Awake()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        katanaEvents = GetComponent<Script.Player.KatanaAnimationEvents>();
        guard = GetComponent<PlayerGuardController>();
        hurtHash = Animator.StringToHash("hurt");
        hurtBackHash = Animator.StringToHash("hurtBack");
        speedHash = Animator.StringToHash("Speed");
        HurtProbe("Awake animator=" + (animator != null ? "ok" : "null"));
    }

    private void Start()
    {
        // 直接找 Health（BattleAttributes 子物体上），不依赖桥接类型
        foreach (var c in GetComponentsInChildren<Component>(true))
        {
            if (c != null && c.GetType().Name == "Health")
            {
                health = c as Health;
                break;
            }
        }

        HurtProbe("Start health=" + (health != null ? health.gameObject.name : "NULL!"));

        if (health == null)
        {
            Debug.LogError("[PlayerHurtController] 未找到 Health 组件，受击反馈不生效", this);
            enabled = false;
            return;
        }

        health.OnHurtReaction.AddListener(OnHurtReaction);
        health.OnChipDamage.AddListener(OnChipDamage);
    }

    private void OnDestroy()
    {
        if (health != null)
        {
            health.OnHurtReaction.RemoveListener(OnHurtReaction);
            health.OnChipDamage.RemoveListener(OnChipDamage);
        }
    }

    /// <summary>
    /// 穿甲伤害回调（2026-10-25 用户定案：BOSS 刀气是穿甲攻击）：
    /// 格挡成功仍吃固定穿甲伤害 —— 只出受伤红边，不播受击动画、不进硬直、不打断格挡、不上无敌帧。
    /// </summary>
    private void OnChipDamage(int damage)
    {
        HurtProbe("OnChipDamage damage=" + damage + " cur=" + health.GetCurrentHealth());
        PlayerHurtVignette.FlashDamage(damage);
        RollbackIfDebugInvulnerable(damage);
    }

    /// <summary>
    /// 组件被禁用/销毁时的残留锁兜底：受击锁挂在 PlayerMove 上，若本组件先被禁用
    /// （Health.Die 会禁用名字里含 "controller" 的组件），hurtLocked 会永久留在 PlayerMove 上。
    /// 死亡时不还（GameFlow 自己上全锁，还了反而覆盖它的锁）；活着时被单独禁用则还回去，
    /// 避免以后加玩家复活/展示模式时变成「活着却永久不能动」。
    /// </summary>
    private void OnDisable()
    {
        if (hurtLockActive && movementProvider != null && (health == null || !health.IsDead()))
            movementProvider.SetHurtLock(false);
        hurtLockActive = false;
    }

    /// <summary>
    /// Health.OnHurtReaction 回调：damage 为本次受到的伤害值（恒为正）。
    /// 只有「普通受伤」发本事件；格挡/招架在 CombatHandler 的裁决里就返回了，不会走到扣血与受击。
    /// </summary>
    private void OnHurtReaction(int damage)
    {
        HurtProbe("OnHurtReaction damage=" + damage + " cur=" + health.GetCurrentHealth());

        // 死亡交给死亡流程处理，不受击动画
        if (health.GetCurrentHealth() <= 0) return;

        // 突刺整段无敌：即使有残留命中事件也不进入受击硬直/打断（Hurtbox 在 PlayerSkill 整段关闭）
        var invincibleSkill = GetComponent<PlayerSkill>();
        if (invincibleSkill != null && invincibleSkill.IsSkillActive)
        {
            HurtProbe("突刺无敌：忽略受击硬直");
            return;
        }

        // 屏幕红晕（受伤反馈，替代受击粒子）：内部取 max 后衰减，不重播 ——
        // 受击 i-frame 内的后续命中已在 CombatHandler/Health 两口过滤，不会走到这里；
        // 但翻滚/大招等其它无敌源、以及同一帧多段结算仍可能连发，叠加+衰减是硬要求。
        PlayerHurtVignette.FlashDamage(damage);

        // 受击反馈照常触发（硬直/无敌/打断）
        HurtProbe("调用 TriggerHurtAnimation 前 animator=" + (animator != null ? "ok state=" + GetAnimStateName() : "NULL"));
        // 用 CombatHandler 命中时暂存的方向触发正/背面受击动画（消费后重置为正面兜底）
        TriggerHurtAnimation(pendingFromBack);
        pendingFromBack = false;
        HurtProbe("TriggerHurtAnimation 后 animator=" + (animator != null ? "ok state=" + GetAnimStateName() : "NULL"));
        stunEndTime = Time.time + stunDuration;
        invincibleEndTime = Time.time + invincibleDuration;

        // 打断攻击与闪避（与 PlayerDodge.StartDodge 的打断处理同款）
        var attackReset = GetComponent<IAttackReset>();
        if (attackReset != null)
        {
            attackReset.ResetAttack();
            attackReset.ClearAttackBuffer();
        }
        // 突刺被受击打断：立即收尾标记（协程若继续跑，尾段会在突刺计时结束后
        // 强行 CrossFade 切走受击动画）。动画由下面的 hurt 触发器接管，不再手动切。
        var skill = GetComponent<PlayerSkill>();
        if (skill != null) skill.CancelSkill(false);
        movementProvider.SetHurtLock(true);    // 受击锁定（独立于攻击锁）
        movementProvider.SetAttackLock(false); // 确保攻击锁已解除（受击打断攻击）
        // 清残留移速：解除帧交还控制后，PlayerMove 不会再按受击前（跑步/冲刺）的旧 currentSpeed
        // 继续按旧方向漂一段——那正是「受击滑步」的另一种形态。
        movementProvider.ResetMoveSpeed();
        hurtLockActive = true;

        // 格挡侧收口：格挡失败自动退格挡（hurt AnyState 打断格挡态）；破防中被打 → EnableControl+
        // 兜底解锁（受击自己的硬直锁接管，缺这步 = 破防中被打永久锁死）。EnableControlPlus 幂等，单锁单释。
        if (guard != null) guard.NotifyHurt();

        // Debug Invulnerable：反馈已触发，把本次掉血回滚（血量不变）
        RollbackIfDebugInvulnerable(damage);
    }

    /// <summary>
    /// 调试「无限血量」：把刚扣掉的血加回去（直接改 currentHealth 字段，不再触发 OnHealthChanged，无递归）。
    /// 注：UI 血条由 OnHealthChanged 驱动，回滚后血条会在下一次事件时对齐。
    /// 普通受击与穿甲伤害都走这里，保证调试开关对两者一致。
    /// </summary>
    private void RollbackIfDebugInvulnerable(int damage)
    {
        if (!debugInvulnerable) return;
        var t = health.GetType();
        var f = t.GetField("currentHealth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        int cur = (int)f.GetValue(health);
        int max = (int)t.GetField("maxHealth").GetValue(health);
        f.SetValue(health, Mathf.Min(cur + damage, max)); // damage 为正，+damage 即回滚掉本次伤害
    }

    /// <summary>
    /// 触发受击动画。fromBack=true 用背面受击（hurtBack trigger），否则正面受击（hurt trigger）。
    /// 受击瞬间把移动速度归零：受击动画期间 Locomotion 混合树停在 Idle 姿态，
    /// 返回过渡淡入时是站姿（与受击末姿态接近），避免"弹回跑步姿态"的突兀。
    /// </summary>
    private void TriggerHurtAnimation(bool fromBack = false)
    {
        HurtProbe("TriggerHurtAnimation 执行 fromBack=" + fromBack + " animator=" + (animator != null ? "ok" : "NULL"));
        if (animator == null) { HurtProbe("animator 为 NULL，无法播受击"); return; }
        animator.SetFloat(speedHash, 0f);
        // 受击瞬间主动关闭武器 hitbox：动画从攻击状态切到 Hurt_F 时，攻击动画里的
        // DisableHitbox 事件不会触发（动画被中断），刀 hitbox 会残留激活（一直能打到 BOSS）。
        if (katanaEvents != null)
        {
            katanaEvents.DisableHitbox();
            HurtProbe("受击主动关闭武器 hitbox");
        }
        // 用 hurt/hurtBack Trigger 触发 AnyState 过渡到 Hurt_F/Hurt_B（控制器 7c56248 设计的方式）。
        if (fromBack)
        {
            animator.ResetTrigger(hurtBackHash);
            animator.SetTrigger(hurtBackHash);
        }
        else
        {
            animator.ResetTrigger(hurtHash);
            animator.SetTrigger(hurtHash);
        }
        lastHurtTriggerTime = Time.time;
    }

    /// <summary>
    /// 受击方向暂存（由 CombatHandler 在命中瞬间调用）：根据攻击者相对玩家的位置
    /// 判断正面/背面受击，供 OnHealthChanged 触发受击动画时消费。
    /// 完全侧面（夹角接近 90°，无法判断正反）时以正面受击兜底。
    /// </summary>
    /// <param name="attackerPosition">攻击者世界坐标</param>
    public void SetHitDirection(Vector3 attackerPosition)
    {
        Vector3 toAttacker = attackerPosition - transform.position;
        toAttacker.y = 0f;
        if (toAttacker.sqrMagnitude < 0.0001f)
        {
            // 攻击者与玩家重合：无法判断方向，正面兜底
            pendingFromBack = false;
            return;
        }
        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        fwd.Normalize();
        float dot = Vector3.Dot(fwd, toAttacker.normalized);
        // dot>0 = 攻击者在玩家前方（正面受击）；dot<0 = 在后方（背面受击）。
        // |dot| < 0.3（夹角约 72°~108°）视为完全侧面，无法判断正反 → 正面兜底。
        pendingFromBack = dot < -0.3f;
        HurtProbe("SetHitDirection dot=" + dot.ToString("0.000") + " fromBack=" + pendingFromBack);
    }

    /// <summary>
    /// 当前 Animator 状态名（探针用，短哈希匹配）。
    /// </summary>
    private string GetAnimStateName()
    {
        try
        {
            var st = animator.GetCurrentAnimatorStateInfo(0);
            var next = animator.GetNextAnimatorStateInfo(0);
            return "curHash=" + st.shortNameHash + " nextHash=" + next.shortNameHash + " nextNorm=" + next.normalizedTime.ToString("0.00");
        }
        catch (System.Exception) { return "?error"; }
    }

    private void Update()
    {
        // 受击动画进入检测探针：SetTrigger(hurt) 后 1.6s 内持续记录 Animator 状态，
        // 覆盖完整受击动画（1.167s）+ 返回过渡，确认 AnyState 过渡切入/弹回的时刻。
        if (hurtProbe && Time.time - lastHurtTriggerTime < 1.6f)
        {
            var st = animator != null ? animator.GetCurrentAnimatorStateInfo(0) : default;
            bool inHurt = st.shortNameHash == HurtCrossfadeHash || st.shortNameHash == Animator.StringToHash("Hurt_F");
            var next = animator != null ? animator.GetNextAnimatorStateInfo(0) : default;
            HurtProbe("Update 检测 inHurt=" + inHurt + " curHash=" + st.shortNameHash + " curNorm=" + st.normalizedTime.ToString("0.00") + " nextHash=" + next.shortNameHash + " nextNorm=" + next.normalizedTime.ToString("0.00"));
        }

        // 受击强力控制结束：「最短硬直已到」且「受击动画已播到解除帧 hurtControlEndFrame」时解锁。
        // ⚠ 解锁 ≠ 动画结束：到解除帧后受击状态仍可能继续播（100f~140f + ExitTime 出边收招），
        //   但玩家控制已交还——有输入时由控制器出边接续（Speed→Locomotion / attacked→A1），
        //   无输入则自然收招。这与突刺 EnableControl、翻滚 125f 是同一套「解锁点 ≠ 动画终点」口径。
        // 只有受击锁在时才能恢复——若攻击锁也在（攻击中被打断后新攻击），
        // CanMove 仍由攻击锁控制，不会误恢复。
        // （IsStunned 与这里同口径：技能/闪避/格挡/大招/处决的入口门禁都读它。）
        if (movementProvider != null && hurtLockActive && !IsHurtControlLocked &&
            GameFlowController.GameplayInputAllowed &&
            health != null && health.GetCurrentHealth() > 0)
        {
            movementProvider.SetHurtLock(false);
            hurtLockActive = false;
            HurtProbe("解除受击控制（动画到第 " + hurtControlEndFrame + " 帧 / 总 " + hurtClipFrames.ToString("0") + " 帧）");
        }
    }

    /// <summary>
    /// 是否处于受击无敌帧（本次受击结算瞬间起 <see cref="invincibleDuration"/> 秒）。
    /// 生效点（两处，缺一不可）：
    ///   ① <see cref="Health.TakeDamage"/> 扣血前经 <see cref="IDamageImmune"/> 询问 → 伤害被整次忽略；
    ///   ② <c>CombatHandler.HandleHitEx</c> 命中入口前置短路 → 连卡肉/镜头/命中音/痛悟都不出，
    ///      否则会出现「有打击反馈却不掉血」的假命中。
    /// </summary>
    public bool IsInvincible => Time.time < invincibleEndTime;

    /// <summary>
    /// <see cref="IDamageImmune"/> 实现：受击无敌帧内免疫一切伤害。
    /// 兜底覆盖绕过 CombatHandler 的直连伤害路径（刀气 SendMessage("TakeDamage")、脚本直接调 Health 等）。
    /// </summary>
    public bool IsDamageImmune(int damage) => IsInvincible;

    /// <summary>
    /// 受击强制控制是否仍在生效（= 玩家现在被锁、不能行动）。
    /// 口径：受击锁在，且（最短硬直未到 **或** 受击动画还没播到解除帧 <see cref="hurtControlEndFrame"/>）。
    /// 解除帧之后即使受击动画还在播，也返回 false —— 玩家可以立即行动。
    /// 行动入口（PlayerSkill/PlayerDodge/PlayerGuard/PlayerUltimateSkill/PlayerExecution）与
    /// PlayerMove 的移动/转向都读本属性。
    /// </summary>
    public bool IsStunned => hurtLockActive && IsHurtControlLocked;

    /// <summary>
    /// 受击控制仍锁着：最短硬直未到，或受击动画还没播到解除帧。
    /// 不含「受击锁是否激活」判断（由 <see cref="IsStunned"/> 叠加），供解锁判定直接复用。
    /// </summary>
    private bool IsHurtControlLocked
    {
        get
        {
            if (Time.time < stunEndTime) return true;
            if (!IsHurtAnimationPlaying) return false;
            return !IsHurtPlaybackPastReleaseFrame();
        }
    }

    /// <summary>
    /// 受击动画（Hurt_F/Hurt_B，含进入/离开的淡入淡出过渡）是否正在播放。
    /// ⚠ 本属性只回答「动画在不在播」，**不再**用作行动门禁——门禁请读 <see cref="IsStunned"/>：
    /// 受击控制只锁到解除帧（默认 100f），之后动画还会继续播完（收招），但玩家已经能动。
    /// 兜底：距最近一次受击触发超过 hurtAnimationMaxDuration（状态机异常卡住）时返回 false。
    /// </summary>
    public bool IsHurtAnimationPlaying
    {
        get
        {
            if (Time.time - lastHurtTriggerTime > hurtAnimationMaxDuration) return false;
            return TryGetActiveHurtState(out AnimatorStateInfo ignored);
        }
    }

    /// <summary>
    /// 当前是否有受击状态在播（当前状态，或正在淡入的下一状态 = 进入受击的过渡期）。
    /// 过渡期也返回 true：受击触发后到 Hurt_* 真正成为当前状态之间有几帧，这段同样要锁住操作。
    /// </summary>
    private bool TryGetActiveHurtState(out AnimatorStateInfo state)
    {
        state = default;
        if (animator == null) return false;
        var cur = animator.GetCurrentAnimatorStateInfo(0);
        if (cur.shortNameHash == HurtCrossfadeHash || cur.shortNameHash == HurtBackStateHash)
        {
            state = cur;
            return true;
        }
        if (animator.IsInTransition(0))
        {
            var next = animator.GetNextAnimatorStateInfo(0);
            if (next.shortNameHash == HurtCrossfadeHash || next.shortNameHash == HurtBackStateHash)
            {
                state = next;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 受击状态是否已播到解除帧（<see cref="hurtControlEndFrame"/>）。
    /// 只认「当前状态」= 受击：进入受击的过渡期当前还是旧状态，此时一定还没到解除帧 ⇒ 返回 false（继续锁）。
    /// </summary>
    private bool IsHurtPlaybackPastReleaseFrame()
    {
        if (animator == null) return false;
        var cur = animator.GetCurrentAnimatorStateInfo(0);
        bool isHurt = cur.shortNameHash == HurtCrossfadeHash || cur.shortNameHash == HurtBackStateHash;
        if (!isHurt) return false;
        // 解除阈值按「片段内第几帧」换算成 normalizedTime：归一化播放时间 × 片段总帧数。
        // 这样 animator.speed 被改（战意凌然攻速等）时，解除时刻跟着动画走，不会提前/滞后。
        float frames = GetHurtClipFrames(cur.shortNameHash);
        return cur.normalizedTime * frames >= hurtControlEndFrame;
    }

    /// <summary>
    /// 受击片段总帧数（按状态缓存）：clip.length × clip.frameRate。
    /// Hurt_F（FBX 帧 24~164）/ Hurt_B（FBX 帧 0~140）导入后都是 140 帧，
    /// 所以两边「第 100 帧」都落在片段 71.4% 处；此处按实际 clip 计算，换素材也不用改代码。
    /// 取不到 clip（animator/控制器异常）时用 hurtClipFramesFallback 兜底。
    /// </summary>
    private float GetHurtClipFrames(int stateHash)
    {
        if (stateHash == hurtClipFramesForHash && hurtClipFrames > 0f) return hurtClipFrames;
        float frames = 0f;
        if (animator != null)
        {
            animator.GetCurrentAnimatorClipInfo(0, hurtClipBuffer);
            if (hurtClipBuffer.Count > 0)
            {
                var clip = hurtClipBuffer[0].clip;
                if (clip != null && clip.length > 0f && clip.frameRate > 0f)
                    frames = clip.length * clip.frameRate;
            }
        }
        // 合理性校验：帧数必须容得下解除帧。读出的帧数比解除帧还小 ⇒ clip 帧率/长度异常（读错素材），
        // 此时按兜底帧数算，等价于「100 / 140」，绝不出现解除帧永远到不了（控制永久不交还）的情况。
        if (frames < hurtControlEndFrame) frames = Mathf.Max(hurtClipFramesFallback, hurtControlEndFrame);
        hurtClipFrames = Mathf.Max(1f, frames);
        hurtClipFramesForHash = stateHash;
        HurtProbe("受击片段帧数=" + hurtClipFrames.ToString("0") + " 解除帧=" + hurtControlEndFrame);
        return hurtClipFrames;
    }

    /// <summary>
    /// 受击链路探针（临时）：写项目根 ProbeLogs/damage_chain_log.txt。
    /// </summary>
    private void HurtProbe(string msg)
    {
        if (!hurtProbe) return;
        try
        {
            string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
            string dir = System.IO.Path.Combine(root, "ProbeLogs");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, "damage_chain_log.txt");
            System.IO.File.AppendAllText(path, "t=" + Time.time.ToString("0.000") + " [Hurt]" + msg + System.Environment.NewLine);
        }
        catch (System.Exception) { }
    }
}
