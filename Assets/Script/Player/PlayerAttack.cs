using System.Collections;
using System.Reflection;
using Script.Base.Interface;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 玩家普攻连段（A1~A4）：连段判定、体力消耗、攻击 buffer、刀光同步、战意凌然攻速。
/// 突刺技能在 PlayerSkill、绝招在 PlayerUltimateSkill（各自独立组件）。
/// </summary>
public class PlayerAttack : MonoBehaviour , IAttackReset
{
    private Animator animator;
    private IMovementProvider movementProvider;
    private Script.Base.BattleAttribute.Stamina stamina;

    private bool wasMoving;
    private bool isAttacking;
    
    private int attackedHash;
    private int turnToMoveHash;
    private int attackedToUnarmHash;
    
    [Header("攻击设置")]
    public float attackBufferedDuration = 0.3f;
    public bool attackBuffered;
    private float attackBufferedStartTime;

    [Tooltip("多段攻击（A3 两刀）的刀破空声主体时长（秒）：起播 = max(该伤害窗开始, 窗结束 − 本值×动画倍速)，" +
             "保证主体音效能盖住伤害帧结尾；后续小尾巴忽略。单段攻击仍按尾段覆盖。用户 2026-10-21 口径")]
    [SerializeField] private float swingMainBodyDuration = 0.25f;

    [Header("体力消耗")]
    [Tooltip("各连段攻击消耗体力（A1~A4，由 PlayerConfig.xlsx 的 attackStaminaCost_A1~A4 配置）")]
    public float[] attackStaminaCosts = { 10f, 8f, 6f, 15f };

    [Header("连段伤害")]
    [Tooltip("各连段攻击伤害（A1~A4，由 PlayerConfig.xlsx 的 attackDamage_A1~A4 配置）")]
    public float[] attackDamages = { 12f, 10f, 7.5f, 18f };

    [Header("攻击吸附（战意 ≥100% 凌然线才解锁；每段起手前的自动贴近，PlayerAttack 表）")]
    [Tooltip("攻击吸附距离（米）：起手每一段普攻前，玩家到 BOSS 范围（CharacterController 胶囊表面）的最短距离" +
             " ≤ 本值（约 3m）时，自动在 attackSnapDuration 内快速位移到 BOSS 身旁；超出不吸附，照常原地出刀")]
    [SerializeField] private float attackSnapRange = 3f;
    [Tooltip("攻击吸附位移时长（秒）：位移与转向都在这段时间内完成（0.2s 内，SmoothStep 插值，与处决同款）")]
    [SerializeField] private float attackSnapDuration = 0.2f;
    [Tooltip("攻击吸附落位间距（米）：位移终点 = 玩家【根节点】距 BOSS 范围（CharacterController 胶囊表面）的距离。" +
             "★ 2026-10-17 对齐占位：本值应等于「玩家直接走到 BOSS 旁边、被拒绝的距离」＝玩家胶囊世界半径（0.30m）。" +
             "比它大 → 玩家已经贴上去后，每段普攻都会被吸附从贴身位置往外拽（实测旧值 1.0m 时差 0.7m）→ 每段重付一次定帧")]
    [SerializeField] private float attackSnapLandingGap = 0.3f;
    [Tooltip("攻击吸附软墙下限（米）：落位间距不允许比它更近；实际落位间距 = max(落位间距, 本值, 物理最小间距)")]
    [SerializeField] private float attackSnapMinGap = 0.28f;
    [Tooltip("接触余量（米）：物理最小间距 = 玩家胶囊世界半径（runtime 实测） + 本值。" +
             "两者之和就是「玩家直接走到 BOSS 旁边、被拒绝的距离」，落点绝不允许比它更近——" +
             "否则物理会把玩家推出去、下一段吸附又把他拽回来 = 每段攻击重吸附（攻击间隔变大的根因）")]
    [SerializeField] private float attackSnapContactMargin = 0.02f;
    [Tooltip("吸附死区（米）：玩家距落点不超过本值时不再位移吸附——只转向、立刻出刀。" +
             "用于消除「BOSS 每帧微动 → 每段攻击都重付一次 attackSnapDuration 定帧」的卡顿" +
             "（旧阈值仅 ±0.02m，实战表现＝贴近 BOSS 攻击时攻击间隔明显变大、远离则正常）。" +
             "调大 = 更多原地出刀；调小 = 更频繁贴身。0 = 关闭死区（任何位置差都吸附）")]
    [SerializeField] private float attackSnapDeadzone = 0.4f;
    [Tooltip("输出攻击吸附日志（每次吸附的目标/落点/实测距离；默认关，调参时打开）")]
    [SerializeField] private bool attackSnapDebugLog = false;

    [Header("起手朝向退化保护（修「普攻连段前后转向」）")]
    [Tooltip("起手朝向的最小有效水平距离（米，默认 0.5）：玩家与锁定目标水平距离小于本值时，" +
             "「目标位置 − 玩家位置」只剩数值噪声，LookRotation 会给出随机朝向 ⇒ 每段普攻朝向乱跳（= 前后转向）。" +
             "小于本值 ⇒ 本次不转向、不吸附，保持现有朝向（几何由突刺穿体/收尾分离负责恢复正常）。" +
             "正常作战距离 ≈ 0.72m（物理贴身下限）以上，所以本值调到 0.6 以内不会影响正常手感")]
    [SerializeField] private float minFaceDirectionDistance = 0.5f;
    [Tooltip("调试：输出起手朝向退化被跳过的日志（默认关）")]
    [SerializeField] private bool debugFaceLog = false;

    [Header("测试")]
    [Tooltip("攻击慢动作系数：1=正常；0.3=攻击动画放慢到 0.3 倍速（伤害帧事件/刀光窗口同步拉长，便于观察贴合度）。仅影响攻击状态期间，回到移动即恢复。")]
    [Range(0.05f, 1f)] public float attackSlowMo = 1f;

    private Script.Base.BattleAttribute.BattleAttributes battleAttributes;
    private Script.Base.BattleAttribute.BattleWill battleWill; // 战意：攻击自动吸附的解锁门槛（≥100%）
    private PlayerGuardController guard; // 格挡/破防互斥（GetLeftButton 入口守卫）
    private PlayerExecution execution;   // 处决（左键最高优先级：可处决时本次左键不普攻）
    private PlayerSkill skillRef;        // 突刺借攻击标记：EnableControl 时按 IsSkillActive 拒绝解锁
    // 刀光播放器（可选组件：不挂则完全不影响攻击逻辑）
    private Script.Player.SwordSlashController slashVfx;

    // 攻击段索引（1=A1, 2=A2, 3=A3, 4=A4）
    private int attackIndex = 1;
    // 当前段内已挥刀次数（A3 有 2 次，每次独立扣体力/设伤害）
    private int swingCountInCombo;
    private float lastStaminaCost; // 最近一刀实际消耗的体力（命中回体用）

    private static readonly int Attack1Hash = Animator.StringToHash("Attack01_1_49f");
    private static readonly int Attack2Hash = Animator.StringToHash("Attack01_2_50f");
    private static readonly int Attack3Hash = Animator.StringToHash("Attack01_3_80f");
    private static readonly int Attack4Hash = Animator.StringToHash("Attack01_4_84f");
    
    void Start()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        // Stamina 组件挂在 BattleAttributes 子物体上（与 Health/Mana 同物体），需在子物体查找
        stamina = GetComponentInChildren<Script.Base.BattleAttribute.Stamina>(true);
        battleAttributes = GetComponentInChildren<Script.Base.BattleAttribute.BattleAttributes>(true);
        battleWill = battleAttributes != null ? battleAttributes.BattleWill : null;
        if (battleWill == null) battleWill = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>(true);
        guard = GetComponent<PlayerGuardController>();
        execution = GetComponent<PlayerExecution>();
        slashVfx = GetComponent<Script.Player.SwordSlashController>();
        
        turnToMoveHash = Animator.StringToHash("turnToMove");
        attackedHash = Animator.StringToHash("attacked");
        attackedToUnarmHash = Animator.StringToHash("attackedToUnarm");
    }
    
    void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        TurnToMove();
        CheckAttackBufferTimeout();
        ApplyAttackBuffer();
        ApplyBurstAttackSpeed();
    }

    /// <summary>
    /// 战意凌然攻速：攻击状态期间 Animator.speed 直接乘 BattleWill.burstSpeedMultiplier
    /// （战意加速倍率，PlayerConfig.xlsx → PlayerBattleWill 表 → burstSpeedMultiplier，1.3 = ×1.3；
    /// 与 PlayerMove 的移速共用同一个倍率，取值即倍率本身）；
    /// 平滑过渡防突兀；Hitstop 冻结期间不写（与 HitstopManager 的 speed 快照/恢复机制互斥）。
    /// </summary>
    private PlayerUltimateSkill ultimateRef; // 大招演出期间 speed 由其协程独占控制
    private void ApplyBurstAttackSpeed()
    {
        if (animator == null) return;
        // 攻击吸附位移期间动画由吸附协程定帧（speed=0）独占，这里不得改写
        if (isAttackSnapping) return;
        if (ultimateRef == null) ultimateRef = GetComponent<PlayerUltimateSkill>();
        if (ultimateRef != null && ultimateRef.IsUltimateActive) return;
        // 处决演出期间 animator.speed 由 PlayerExecution 独占（起手定格 0 → 播完恢复），此处不得改写
        if (execution != null && execution.IsExecutionActive) return;
        var will = battleAttributes != null ? battleAttributes.BattleWill : null;
        float target = 1f;
        if (will != null && will.CanBurst() && isAttacking)
            target = will.burstSpeedMultiplier; // 1.3 = ×1.3（取值即倍率本身：不做 1+ 加成、也不除 100）
        animator.speed = Mathf.MoveTowards(animator.speed, target, Time.deltaTime * 4f);
    }

    /// <summary>最近一刀实际消耗的体力（战意凌然命中回体用）。</summary>
    public float LastStaminaCost => lastStaminaCost;

    /// <summary>技能脚本借用攻击标记：突刺/大招起手置位、结束复位（buffer 与攻速 buff 依赖它）。</summary>
    public void SetAttacking(bool attacking) { isAttacking = attacking; }
    /// <summary>普攻或借标记的技能演出进行中。</summary>
    public bool IsAttacking => isAttacking;

    
    public void GetLeftButton(InputAction.CallbackContext ctx)
    {
        if (!ctx.performed) return;
        // 突刺强控：整段突刺期间左键既不普攻也不进攻击 buffer（防普攻预输入抢掉突刺收尾）
        if (skillRef == null) skillRef = GetComponent<PlayerSkill>();
        if (skillRef != null && skillRef.IsSkillActive) return;
        // 破防/反应中（IsControlLocked）：全锁不吃攻击输入（也不进 buffer）
        if (guard != null && guard.IsControlLocked) return;
        // 处决优先（最高优先级，先于格挡打断与连段）：自由状态下 5m 内存在可被处决实体时，
        // 本次左键被处决消费——攻击被替换为处决演出（TryExecute 内部完成全部条件判定）
        if (execution == null) execution = GetComponent<PlayerExecution>();
        if (execution != null && execution.IsExecutionActive) return; // 处决演出期间左键一律不普攻
        if (execution != null && execution.TryExecute()) return;
        // 格挡中按下攻击：立刻打断格挡起 A1（StartAttack 成手才放格挡锁，体力不足保持格挡）
        if (guard != null && guard.IsGuardActive)
        {
            if (StartAttack()) guard.NotifyAttackBreak();
            return;
        }
        if (!movementProvider.CanMove) StartAttackBuffer();
        else StartAttack();
    }

    /// <summary>起手一段攻击。返回 false=体力预检未过未起手（格挡打断路径据此保持格挡）。</summary>
    private bool StartAttack()
    {
        // 判断本次攻击是第几段（由当前 Animator 状态决定：Locomotion→A1，Attack1→A2...）
        DetermineAttackIndex();
        swingCountInCombo = 0;

        // 预检：当前段第一刀体力够不够，不够不能起手（实际消耗在每次挥刀 OnAttackSwing）
        float firstSwingCost = GetStaminaCost(attackIndex);
        if (stamina != null && stamina.GetCurrentStamina() < firstSwingCost)
        {
            return false;
        }

        movementProvider.EnableBuffedRotate();

        // 锁定转向（锁定功能，与战意/攻击吸附无关）：锁定目标时，本次攻击起手立即朝目标对齐。
        // 100% 之前虽然不做吸附位移，但「锁定了 BOSS 就一定转向」照旧——PlayerMove.UpdateAttackRotate
        // 本身也会一次性转向，这里再提前落定，保证短前摇攻击也一定是朝目标出刀。
        FaceLockedTargetOnAttackStart();

        // 收格挡混合中起手：先截断收格挡混合再上触发器——否则 Animator「过渡进行中不可打断」
        // 会让 attacked 等到收格挡混合播完才生效（表现＝松键瞬间按攻击像预输入一样没反应）。
        if (guard != null) guard.NotifyActionStarted();

        // 攻击吸附：attackSnapRange 内有 BOSS → 先在 attackSnapDuration 内位移到 BOSS 身旁再起手。
        // 位移期间动画定帧 + 锁操控，表现=「先贴身、再出刀」；位移结束后由协程触发器起手。
        // 已在落点 attackSnapDeadzone 内则不吸附（只转向、立刻起手）——否则每段普攻都要多付一次定帧。
        // 吸附接管时本次 StartAttack 直接返回 true（不要再 SetTrigger，否则动画在位移前就开播）。
        if (BeginAttackSnap()) return true;

        animator.SetTrigger(attackedHash);
        isAttacking = true;
        PlayAttackStartSound();   // 用户口径：攻击动画一开始就响（不等伤害帧）
        return true;
    }

    /// <summary>
    /// 挥刀音调度：本段每个伤害窗放一声。单段（A1/A2/A4）按尾段覆盖，让整条音效结尾落在窗结束；
    /// A3 两刀（多伤害窗）按用户 2026-10-21 口径，只保证「刀破空声主体」大概覆盖伤害帧结尾，
    /// 起播 = max(窗开始, 窗结束 − swingMainBodyDuration)，后续小尾巴忽略。
    /// </summary>
    private void PlayAttackStartSound()
    {
        StartCoroutine(PlaySwingSoundsAligned());
    }

    /// <summary>
    /// 取当前段的攻击 clip（缓存查找，不等 Animator 过渡）：避免「等 clip 切过来」把音效
    /// 拖到 0.1~0.2s 后才播——A3 第一刀会因此错过伤害窗。clip 名形如
    /// GhostSamurai_APose_Attack01_3_Root。
    /// </summary>
    private AnimationClip GetAttackClip(int segment)
    {
        if (animator == null || animator.runtimeAnimatorController == null) return null;
        string key = "Attack01_" + segment + "_";
        var clips = animator.runtimeAnimatorController.animationClips;
        for (int i = 0; i < clips.Length; i++)
            if (clips[i] != null && clips[i].name.Contains(key)) return clips[i];
        return null;
    }

    private System.Collections.IEnumerator PlaySwingSoundsAligned()
    {
        var audio = Script.Audio.AudioManager.Get();
        if (audio == null || animator == null) yield break;

        // 直接从 AnimatorController 的 clip 列表取事件：不依赖「当前过渡是否已切到本段」
        AnimationClip clip = GetAttackClip(attackIndex);
        if (clip == null) { audio.PlayKatanaSwing(attackIndex); yield break; }

        var starts = new System.Collections.Generic.List<float>();
        var ends = new System.Collections.Generic.List<float>();
        foreach (var e in clip.events)
        {
            if (e.functionName == "EnableHitbox") starts.Add(e.time);
            else if (e.functionName == "DisableHitbox") ends.Add(e.time);
        }
        int n = Mathf.Min(starts.Count, ends.Count);
        if (n <= 0) { audio.PlayKatanaSwing(attackIndex); yield break; }

        float soundLen = audio.KatanaSwingClipLength(attackIndex);
        bool multiWindow = n > 1;   // A3 两刀：用户要求主体破空声覆盖伤害帧结尾
        int stateHash = GetAttackStateHash(attackIndex);

        // 等状态真正进入本段攻击（过渡期间 current state 还是上一段），之后每帧读
        // AnimatorStateInfo.normalizedTime 换算成 clip 时间——不用墙钟累计，编辑器卡一帧
        // 或卡肉/慢放都不会让音效跳拍。
        float stateWait = 0f;
        while (stateWait < 0.45f && animator.GetCurrentAnimatorStateInfo(0).shortNameHash != stateHash)
        {
            stateWait += Time.deltaTime;
            yield return null;
        }
        if (animator.GetCurrentAnimatorStateInfo(0).shortNameHash != stateHash)
        {
            audio.PlayKatanaSwing(attackIndex); // 状态没进去（异常）：保底一声，避免协程卡死
            yield break;
        }

        for (int i = 0; i < n; i++)
        {
            while (true)
            {
                var st = animator.GetCurrentAnimatorStateInfo(0);
                if (st.shortNameHash != stateHash) { yield return null; continue; } // 已离开攻击状态
                float speed = Mathf.Max(0f, st.speed * Mathf.Max(0f, animator.speed));
                if (speed <= 0.0001f) { yield return null; continue; } // 卡肉冻结：等动画恢复

                // AnimatorStateInfo.length 是状态时长（含 state.speed）；乘回 st.speed 才是 clip 时间。
                float clipTime = st.length * st.speed * Mathf.Clamp01(st.normalizedTime);
                float targetClip;
                if (multiWindow)
                {
                    // 2026-10-21 用户口径：A3 两刀只保证「刀破空声主体」大概覆盖伤害帧结尾，
                    // 后续小尾巴忽略。起播 = max(该窗开始, 窗结束 − 主体时长换算到 clip 时间)，
                    // 这样主体从头响到窗尾；不再按上一窗结束做限制。
                    float mainBodyClip = Mathf.Max(0.01f, swingMainBodyDuration) * speed;
                    targetClip = Mathf.Max(starts[i], ends[i] - mainBodyClip);
                }
                else
                {
                    // 单段攻击仍按尾段覆盖：伤害窗结束 − 整条音效长度，夹到 0
                    targetClip = Mathf.Max(0f, ends[i] - soundLen * speed);
                }
                if (clipTime >= targetClip) break;

                yield return null;
            }

            audio.PlayKatanaSwing(attackIndex);
        }
    }

    /// <summary>第 1~4 段攻击对应的 Animator 状态 hash。</summary>
    private int GetAttackStateHash(int segment)
    {
        switch (segment)
        {
            case 1: return Attack1Hash;
            case 2: return Attack2Hash;
            case 3: return Attack3Hash;
            default: return Attack4Hash;
        }
    }

    /// <summary>
    /// 每次挥刀（EnableHitbox 事件触发）：按当前段消耗体力 + 设置该刀伤害。
    /// A3 两次挥刀 → 每刀独立扣体力(6)和设伤害(7.5)。
    /// 规则：段已起手则刀刀正常（体力不足不倒扣伤害）——起手预检已保证第一刀够扣，
    /// 连段中途体力耗尽的唯一后果是 StartAttack 预检挡住下一段（如 A3 后接不上 A4）。
    /// </summary>
    public void OnAttackSwing()
    {
        swingCountInCombo++;

        // 每刀尝试消耗体力（A3 两次挥刀各扣 6）；不足则本刀不扣，但不影响攻击本身
        float cost = GetStaminaCost(attackIndex);
        if (stamina != null)
        {
            stamina.ConsumeStamina(cost);
        }
        lastStaminaCost = cost;

        // 伤害始终按段配置设置（段内不因体力不足而削伤）；
        // 冲击力每刀覆盖写 1（2026-10-23 口径）：平常 BOSS 强韧度 1 → 1<=1 打不断；
        // 失衡 BOSS -1 → 1>-1 可打断；蓄力 2/4 → 普攻打不断（顺带覆盖技能残留冲击力）
        if (battleAttributes != null)
        {
            battleAttributes.SetCurrentAttackDamage(GetDamage(attackIndex));
            battleAttributes.SetCurrentAttackImpact(1f);
        }

        // 刀光：与本事件严格同步（伤害帧开始 = 刀光出现），时长由预设控制（≈伤害窗口）
        if (slashVfx != null)
        {
            slashVfx.PlaySlash(attackIndex, swingCountInCombo);
        }

        // 第二刀的音效已由 PlaySwingSoundsAligned() 按「每个伤害窗一声 + 尾段对齐」统一排好，
        // 这里不再补音（否则会和调度重复）。

        // 挥刀音已前移到「动画开始」那一刻（PlayAttackStartSound），伤害帧这里不再重复播。
    }

    /// <summary>
    /// 编辑器检视用：强制直接播放指定段的攻击状态（segment 1~4；0=按当前连段续）。
    /// 绕开体力预检与输入，动画事件链（DisableControl/EnableHitbox/EnableControl）照常触发，
    /// 供 SwordSlashController 的轨迹录制取到真实伤害帧时刻。
    /// </summary>
    public bool DebugForceAttack(int segment = 0)
    {
        if (animator == null || isAttacking) return false;
        int idx = (segment >= 1 && segment <= 4) ? segment : attackIndex;
        attackIndex = idx;
        swingCountInCombo = 0;
        int hash = idx == 1 ? Attack1Hash : idx == 2 ? Attack2Hash : idx == 3 ? Attack3Hash : Attack4Hash;
        animator.Play(hash, 0, 0f);
        isAttacking = true;
        return true;
    }

    /// <summary>
    /// 根据当前 Animator 状态确定本次攻击段（1=A1...4=A4）。
    /// </summary>
    private void DetermineAttackIndex()
    {
        if (animator == null) return;
        var cur = animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
        if (cur == Attack1Hash) attackIndex = 2;
        else if (cur == Attack2Hash) attackIndex = 3;
        else if (cur == Attack3Hash) attackIndex = 4;
        else if (cur == Attack4Hash) attackIndex = 1; // A4 后再按 → 回到 A1
        else attackIndex = 1; // Locomotion/其他 → A1
    }

    /// <summary>
    /// 取第 index 段的体力消耗（越界用 A1）。
    /// </summary>
    private float GetStaminaCost(int index)
    {
        if (attackStaminaCosts == null || attackStaminaCosts.Length == 0) return 0f;
        int i = Mathf.Clamp(index - 1, 0, attackStaminaCosts.Length - 1);
        return attackStaminaCosts[i];
    }

    /// <summary>
    /// 取第 index 段的伤害（越界用 A1）。
    /// </summary>
    public float GetDamage(int index)
    {
        if (attackDamages == null || attackDamages.Length == 0) return 0f;
        int i = Mathf.Clamp(index - 1, 0, attackDamages.Length - 1);
        return attackDamages[i];
    }
    
    private void StartAttackBuffer()
    {
        attackBuffered = true;
        attackBufferedStartTime = Time.time;
    }
    
    private void ApplyAttackBuffer()
    {
        if (!attackBuffered || !movementProvider.CanMove) return;
        // 处决优先：替换窗口开放期间，这次预输入不再续下一段普攻，而是被替换为处决
        //（窗口 = 失衡全局缓速结束 + 强制锁 1s 之后；锁内 TryExecute 一律返回 false，照常普攻）
        if (execution == null) execution = GetComponent<PlayerExecution>();
        if (execution != null && execution.TryExecute())
        {
            attackBuffered = false;
            return;
        }
        StartAttack();
        attackBuffered = false;
    }
    
    private void CheckAttackBufferTimeout()
    {
        if (attackBuffered && Time.time >= attackBufferedStartTime + attackBufferedDuration)
            attackBuffered = false;
    }
    
    private void TurnToMove()
    {
        if (movementProvider == null) return;
        
        var isMoving = movementProvider.IfMove();
        if (!wasMoving && isMoving && movementProvider.CanMove && !attackBuffered && !isAttacking)
            animator.SetTrigger(turnToMoveHash);
        wasMoving = isMoving;
    }

    // 攻击自然结束，回到移动
    private void AttackEndToUnarm()
    {
        // 定格 scrub 顺带触发时吞掉：SetTrigger 会在状态机里强行跳出攻击态，毁掉定格
        if (slashVfx != null && slashVfx.inspectReady) return;
        animator.SetTrigger(attackedToUnarmHash);
    }
    
    // 攻击开始，插入在攻击动画第0帧
    public void DisableControl()
    {
        // 检视定格期间被帧步 scrub 顺带触发的动画事件不是真实攻击起点：整体吞掉，
        // 否则会覆写定格用的 animator.speed=0，玩家脱离定格继续播攻击。
        if (slashVfx != null && slashVfx.inspectReady) return;
        animator.ResetTrigger("attacked");
        movementProvider.SetAttackLock(true);   // 攻击锁定（与受击锁独立，不碰受击锁）
        animator.speed = attackSlowMo;          // 测试：攻击期间动画降速（事件时间同步变慢）
        if (slashVfx != null) slashVfx.slowMotion = attackSlowMo; // 刀光存续/跟随窗口按同倍数拉长
    }
    
    // 攻击结束，插入在攻击动画每段结束帧
    public void EnableControl()
    {
        // 同上：定格 scrub 越过结束帧事件时吞掉。退出检视后动画自然播到真正结束帧会再次调用，届时正常收尾。
        if (slashVfx != null && slashVfx.inspectReady) return;
        // ★ 2026-10-23：突刺借用 isAttacking 标记；Skill clip 也有同名 EnableControl 事件（1.283s / 48.7%），
        //   以前这里会把移动锁提前解开 ⇒ 玩家一推方向就被 Skill→Locomotion 的 Speed>0.1 出边打断。
        //   突刺期间一律不解锁，解锁交给 PlayerSkill.FinalizeSkill（Skill 状态 exitTime 0.905 离开时）。
        if (skillRef == null) skillRef = GetComponent<PlayerSkill>();
        if (skillRef != null && skillRef.IsSkillActive) return;
        isAttacking = false;
        movementProvider.SetAttackLock(false);  // 攻击解锁（仅解除攻击锁）
        movementProvider.DisableBuffedRotate();
        wasMoving = false;
        animator.speed = 1f;                    // 恢复常速（非攻击期不受慢动作影响）
    }
    
    // 接口实现
    public void ResetAttack()
    {
        // 吸附位移途中被打断（受击/闪避）：立刻取消位移并还原碰撞解耦，避免角色卡在半路/带锁
        CancelAttackSnap();
        // 受击/闪避打断攻击时攻击动画被接走，段尾 EnableControl 事件不会再触发：
        // 这里必须连 isAttacking 一起清，否则攻速 buff（isAttacking 门控）会滞留到下一次完整攻击
        isAttacking = false;
        movementProvider.SetAttackLock(false);  // 打断攻击：解除攻击锁
        animator.ResetTrigger("attacked");
        // 吸附位移中途被打断时 animator.speed 已被攻击吸附的定帧协程压成 0：这里必须还原，
        // 否则接手的受击/闪避动画会以 0 速起步——受击动画帧号不走，解除帧（100f）与整段硬直一起被推迟。
        // hitstop 冻结期不写（冻结/恢复由 HitstopManager 负责，抢写会破坏它的原速快照）。
        if (animator != null && (HitstopManager.Instance == null || !HitstopManager.Instance.IsFrozen))
            animator.speed = 1f;
    }

    public void ClearAttackBuffer()
    {
        attackBuffered = false;
    }

    // ===== 攻击吸附（每段普攻起手前的自动贴近，仅战意 ≥100% 解锁）=========================
    // ★ 解锁门槛（2026-10-18）：战意 ≥100%（战意凌然线，BattleWill.CanBurst）才启用本段吸附位移。
    //   100% 之前 BeginAttackSnap() 直接返回 false ⇒ 不自动贴身，普攻照常原地出刀；
    //   **锁定转向不属于本门槛**：锁定了 BOSS 就一定转向（StartAttack 里 FaceLockedTargetOnAttackStart()，
    //   另 PlayerMove.UpdateAttackRotate 也会做锁定期一次性转向）。
    //   凌然期（100%~200%）才有下述吸附；大招 ConsumeAll 清空战意后重新锁上。
    // 语义：每一段普攻起手前，若玩家到 BOSS 范围（CharacterController 胶囊表面）的距离 ≤ attackSnapRange
    // （攻击吸附距离，表值 3.5m），先在 attackSnapDuration 内快速位移到「距 BOSS 范围 gap」的落点并转向 BOSS，
    // 然后才出刀；超出吸附距离不吸附（照常原地出刀）。
    // 几何与处决同款：距离/落位一律以 BOSS 的 CharacterController 胶囊为准
    // （玩家到 BOSS 范围 = |玩家 − 轴心| − 半径），落点固定在玩家↔BOSS 连线上（保持来向，不绕背）。
    // gap = max(attackSnapLandingGap, attackSnapMinGap, 物理最小间距)；
    // 物理最小间距 = 玩家胶囊世界半径 + attackSnapContactMargin ⇒ 落点不会比「玩家走过去会被物理拒绝的距离」更近。
    // 位移期间：停掉角色互推（玩家 CharacterBlocker / BOSS BlockerCapsule / 玩家 CC × BOSS 碰撞体）、
    // 由协程独占位置与朝向、把动画定帧在第 0 帧——所以表现是「先贴身、再出刀」，与处决一致。
    // 落位间距下限 = 物理最小间距（玩家胶囊世界半径 + 接触余量）=「玩家直接走到 BOSS 旁边被拒绝的距离」，
    // 保证落点就是玩家本来能站的位置（2026-10-17 对齐占位；旧值 1.0m 比物理最小远 0.7m ⇒ 每段攻击重吸附）。
    // 距落点 attackSnapDeadzone（默认 0.4m）以内不再吸附：只转向、立刻出刀。
    // 旧阈值 ±0.02m 太小——BOSS 每帧都在动（AI 控距 3m / 受击位移 / 互推），导致每段普攻都重付一次
    // attackSnapDuration 定帧（0.3s），实战＝「靠近 BOSS 攻击时攻击间隔明显变大」。

    private bool isAttackSnapping;              // 吸附位移进行中（协程独占位置/朝向/animator.speed）
    private Coroutine attackSnapRoutine;
    private Vector3 attackSnapPoint;            // 本次落点（世界坐标）
    private Quaternion attackSnapRot;           // 本次起手朝向（面向 BOSS）
    private Script.Base.Hitbox.CharacterBlocker snapBlocker;  // 玩家阻挡器（位移期停用）
    private bool snapBlockerWasEnabled = true;                // 还原用：原启用状态
    private CharacterController snapPlayerCC;                 // 玩家胶囊（位移期对 BOSS 碰撞体忽略碰撞）
    private Transform snapBoss;                               // 吸附目标 BOSS（收尾补回自忽略用）
    private bool snapRootMotionPrev = true;                   // 位移前 Animator.applyRootMotion 原值（结束后还原）
    private readonly System.Collections.Generic.List<GameObject> snapHiddenCapsules = new System.Collections.Generic.List<GameObject>();
    private readonly System.Collections.Generic.List<Collider> snapIgnoredPairs = new System.Collections.Generic.List<Collider>();
    private TargetingSystem targeting;

    /// <summary>吸附位移进行中（外部查询用）。</summary>
    public bool IsAttackSnapping => isAttackSnapping;

    private void OnDisable()
    {
        CancelAttackSnap(); // 组件/物体被禁用时兜底还原碰撞解耦
    }

    /// <summary>
    /// 攻击起手的锁定转向（锁定功能，与战意/攻击吸附无关）：
    /// 锁定目标存在时，立即把朝向对齐到「玩家 → 目标」的水平方向。
    /// 100% 战意之前没有吸附位移，但锁定转向照旧保留——用户口径：「锁定了 BOSS 那一定会转向」。
    /// 与 PlayerMove.UpdateAttackRotate 的锁定期一次性转向同向，这里提前落定，避免短前摇攻击打空。
    /// </summary>
    private void FaceLockedTargetOnAttackStart()
    {
        if (targeting == null) targeting = GetComponent<TargetingSystem>();
        if (targeting == null || !targeting.HasTarget) return;
        Transform target = targeting.CurrentTarget;
        if (target == null) return;
        Vector3 dir = target.position - transform.position;
        dir.y = 0f;
        if (dir.sqrMagnitude < 0.0001f) return;
        // 退化保护（2026-10-22）：玩家与目标几乎重合（站在 BOSS 身体里/轴心上）时，水平方向只剩噪声，
        // LookRotation 会给出随机朝向 ⇒ 每段普攻的起手朝向乱跳（表现＝前后转向）。
        // 这种情况保持现有朝向（不转），交给突刺穿体/收尾分离去把几何恢复正常。
        float minFace = Mathf.Max(0f, minFaceDirectionDistance);
        if (minFace > 0f && dir.sqrMagnitude < minFace * minFace)
        {
            if (debugFaceLog)
                Debug.Log("[Attack] 起手朝向退化：到目标水平距离 " + dir.magnitude.ToString("F2")
                    + "m < " + minFace.ToString("F2") + "m ⇒ 不转向（保持当前朝向）");
            return;
        }
        transform.rotation = Quaternion.LookRotation(dir.normalized, Vector3.up);
    }

    /// <summary>
    /// 攻击自动吸附的解锁条件：战意 ≥100%（战意凌然线 = <see cref="Script.Base.BattleAttribute.BattleWill.CanBurst"/>）。
    /// 100% 之前**没有吸附位移**——不自动贴脸，普攻照常原地出刀；
    /// **锁定转向不受本门槛影响**（由 <see cref="FaceLockedTargetOnAttackStart"/> 负责，锁定 BOSS 就一定转向）。
    /// 凌然期（100%~200%）才有「先贴身、再出刀」；大招 ConsumeAll 把战意打回 0 后重新锁上。
    /// 找不到战意组件时按「未解锁」处理（严格满足「100% 之前无此功能」）。
    /// </summary>
    private bool IsAttackSnapUnlocked()
    {
        if (battleWill == null && battleAttributes != null) battleWill = battleAttributes.BattleWill;
        if (battleWill == null) battleWill = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>(true);
        if (battleWill == null) return false;

        if (battleWill.CanBurst()) return true;

        if (attackSnapDebugLog)
            Debug.Log("[AttackSnap] A" + attackIndex + " 战意 " + battleWill.GetCurrentWill().ToString("0.0") + "/"
                + battleWill.GetMaxWill().ToString("0.0") + "（未达 100% 凌然线）：吸附未解锁，原地出刀");
        return false;
    }

    /// <summary>
    /// 起手吸附：需要吸附并已接管起手返回 true（调用方不要再 SetTrigger，否则动画会在位移前开播）；
    /// 不需要吸附（战意未达 100% / 无 BOSS / 超出吸附距离 / 已在落点上）返回 false，照常起手。
    /// </summary>
    private bool BeginAttackSnap()
    {
        if (animator == null || movementProvider == null) return false;

        // ⓪ 解锁门槛：战意 ≥100%。100% 之前不做吸附位移（锁定转向不受影响），照常原地出刀。
        if (!IsAttackSnapUnlocked()) return false;

        Transform boss = FindAttackSnapBoss(out CharacterController bossCC);
        if (boss == null) return false;

        // ① BOSS 范围 = CharacterController 胶囊（轴心 + 水平半径）；没有 CC 时退回锚点 + 默认半径
        Vector3 axis; float bodyCr;
        if (bossCC != null)
        {
            axis = BodyAxisFlat(bossCC);
            bodyCr = BodyRadius(bossCC);
        }
        else
        {
            axis = new Vector3(boss.position.x, 0f, boss.position.z);
            bodyCr = 0.5f;
        }

        Vector3 flatSelf = transform.position; flatSelf.y = 0f;
        Vector3 bossToSelf = flatSelf - axis;
        float axisDist = bossToSelf.magnitude;
        float surfaceDist = Mathf.Max(0f, axisDist - bodyCr);   // 玩家到 BOSS 范围的最短距离

        // 退化保护（2026-10-22）：玩家已经站在 BOSS 轴心附近时，bossToSelf 只剩噪声——
        // 此时算出的落点会随机落在 BOSS 的某一侧（每次吸附跳一个方向 = 「前后转向」），
        // 朝向 faceDir = -lineDir 也跟着翻。这种几何直接不吸附、不转向，交给恢复手段处理。
        if (axisDist < Mathf.Max(0f, minFaceDirectionDistance))
        {
            if (attackSnapDebugLog)
                Debug.Log("[AttackSnap] A" + attackIndex + " 玩家到 BOSS 轴心仅 " + axisDist.ToString("0.00")
                    + "m < " + minFaceDirectionDistance.ToString("0.00") + "m（几何退化）：不吸附、不转向");
            return false;
        }

        if (surfaceDist > attackSnapRange)                      // 超出攻击吸附距离：不吸附
        {
            if (attackSnapDebugLog)
                Debug.Log("[AttackSnap] A" + attackIndex + " 距 BOSS 范围 " + surfaceDist.ToString("0.00")
                    + "m > 吸附距离 " + attackSnapRange.ToString("0.00") + "m：不吸附，原地起手（本段无附加延迟）");
            return false;
        }

        // ② 落点：玩家↔BOSS 连线上、距 BOSS 范围一个落位间距的那一点。
        //    间距 = max(落位间距, 软墙下限, 物理最小间距)。
        //    ⚠ 物理最小间距 = 玩家胶囊世界半径 + 接触余量 =【玩家直接走到 BOSS 旁边、被拒绝的距离】。
        //    落点绝不允许比它更近：旧配置落位 1.0m 比它远 0.7m，玩家一贴上去，每段普攻的吸附
        //    都会把他从贴身位置往外拽 0.7m（远超死区 0.4m）→ 每段重付一次 attackSnapDuration 定帧。
        float playerCapsuleR = PlayerCapsuleWorldRadius();
        float contactGap = playerCapsuleR + attackSnapContactMargin;
        float gap = Mathf.Max(Mathf.Max(attackSnapLandingGap, attackSnapMinGap), contactGap);
        if (attackSnapDebugLog)
        {
            if (attackSnapLandingGap < attackSnapMinGap)
                Debug.LogWarning("[AttackSnap] 落位间距 " + attackSnapLandingGap.ToString("0.00")
                    + "m < 软墙下限 " + attackSnapMinGap.ToString("0.00") + "m → 已按下限落位");
            if (attackSnapLandingGap < contactGap - 0.0001f)
                Debug.Log("[AttackSnap] 落位间距 " + attackSnapLandingGap.ToString("0.00")
                    + "m < 物理最小间距 " + contactGap.ToString("0.00") + "m（玩家胶囊 " + playerCapsuleR.ToString("0.00")
                    + "m + 余量 " + attackSnapContactMargin.ToString("0.00")
                    + "m）→ 已对齐到「走到 BOSS 旁被拒绝的距离」");
        }
        float standAxisDist = bodyCr + gap;
        Vector3 lineDir = axisDist > 0.0001f ? bossToSelf / axisDist : FallbackBossToPlayer(boss);
        Vector3 standPoint = axis + lineDir * standAxisDist;
        standPoint.y = transform.position.y;                    // 高度不变（贴地/重力自己管）

        // ③ 朝向：玩家 → BOSS 轴心（面向 BOSS 才保证刀打到；连线退化时 -lineDir 恒有效）
        Vector3 faceDir = -lineDir; faceDir.y = 0f;
        if (faceDir.sqrMagnitude < 0.0001f) faceDir = boss.forward;
        faceDir.y = 0f;
        if (faceDir.sqrMagnitude < 0.0001f) faceDir = Vector3.forward;
        attackSnapRot = Quaternion.LookRotation(faceDir.normalized, Vector3.up);
        attackSnapPoint = standPoint;

        float moveDist = Vector3.Distance(flatSelf, new Vector3(standPoint.x, 0f, standPoint.z));
        // 死区内（默认 ±0.4m）：只转向、立刻出刀——不付吸附定帧的 attackSnapDuration。
        // 旧阈值是 ±0.02m，等于"BOSS 微动 2cm 就再吸附一次"；而 BOSS 每帧都在动
        // （AI 控距 / 受击位移 / 角色互推），实战表现为"贴近 BOSS 时每一段攻击间隔都多一次定帧"。
        float snapDeadzone = Mathf.Max(0f, attackSnapDeadzone);
        if (moveDist <= snapDeadzone)
        {
            transform.rotation = attackSnapRot;
            if (attackSnapDebugLog)
                Debug.Log("[AttackSnap] A" + attackIndex + " 已在吸附落点 ±" + snapDeadzone.ToString("0.00")
                    + "m 死区内（需位移 " + moveDist.ToString("0.00") + "m）：只转向不吸附，直接起手（距 BOSS 范围 "
                    + surfaceDist.ToString("0.00") + "m）");
            return false;
        }

        // ④ 接管起手：锁操控/清残留速度/朝向由协程独占 + 停角色互推 + 动画定帧
        isAttackSnapping = true;
        isAttacking = true;
        movementProvider.SetAttackLock(true);
        movementProvider.ResetMoveSpeed();
        movementProvider.CancelAttackRotate();  // 位移期朝向由本协程独占，防攻击转向每帧抢
        BeginSnapPassThrough(boss);
        animator.speed = 0f;
        // 关 root motion：武士刀攻击 clip 是 Bake Into Pose 导入，applyRootMotion=true 时 Animator 每帧
        // 把 transform 写回 clip 起始位姿，会逐帧撤销本协程的位移（与突刺/大招传送"没生效"同款坑）。
        // 位移结束、触发攻击前还原，攻击自身的根运动表现完全不变。
        snapRootMotionPrev = animator.applyRootMotion;
        animator.applyRootMotion = false;

        attackSnapRoutine = StartCoroutine(AttackSnapRoutine());
        if (attackSnapDebugLog)
            Debug.Log("[AttackSnap] 攻击吸附起手（A" + attackIndex + "）：玩家距 BOSS 范围 "
                + surfaceDist.ToString("0.00") + "m ≤ 吸附距离 " + attackSnapRange.ToString("0.00")
                + "m → " + attackSnapDuration.ToString("0.00") + "s 内位移 " + moveDist.ToString("0.00")
                + "m（落位间距 " + gap.ToString("0.00") + "m，BOSS 范围半径 " + bodyCr.ToString("0.00") + "m）");
        return true;
    }

    /// <summary>
    /// 吸附位移协程：SmoothStep 插值位置与朝向，全程把动画定帧在第 0 帧；
    /// 位移结束 → 解除定帧并触发 attacked 起手（动画事件链/攻速写入照常接管）。
    /// </summary>
    private IEnumerator AttackSnapRoutine()
    {
        float t = 0f;
        float dur = Mathf.Max(attackSnapDuration, 0.0001f);
        Vector3 from = transform.position;
        Quaternion fromRot = transform.rotation;
        while (t < dur)
        {
            if (!isAttacking)
            {
                // 受击/闪避打断（ResetAttack 已清 isAttacking 并解锁）：放弃本次起手
                FinishAttackSnap(true);
                yield break;
            }
            t += Time.deltaTime;
            float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / dur));
            transform.position = Vector3.Lerp(from, attackSnapPoint, k);
            transform.rotation = Quaternion.Slerp(fromRot, attackSnapRot, k);
            // 定帧重申：DisableControl/攻速写入可能把 speed 写回，这里每帧压回 0；
            // 顺带清 attackedToUnarm（上一段段尾动画事件置的位）——否则 AnyState 会在位移期把状态
            // 拉去收刀，连段被掐断成 A1。
            if (animator != null)
            {
                animator.speed = 0f;
                animator.ResetTrigger(attackedToUnarmHash);
            }
            yield return null;
        }
        transform.position = attackSnapPoint;
        transform.rotation = attackSnapRot;
        FinishAttackSnap(false);   // 内含 root motion 还原（攻击自身根运动照旧）
        // 位移结束才起手：恢复动画速度（与 DisableControl 同款 attackSlowMo）并触发攻击
        if (animator != null)
        {
            animator.speed = attackSlowMo;
            animator.SetTrigger(attackedHash);
            PlayAttackStartSound();   // 吸附结束后动画才真正开播，声音对齐这一刻
        }
    }

    /// <summary>吸附位移收尾：清标记、还原碰撞解耦（不动攻击锁——攻击锁由本次攻击接管）。</summary>
    private void FinishAttackSnap(bool aborted)
    {
        isAttackSnapping = false;
        attackSnapRoutine = null;
        if (animator != null) animator.applyRootMotion = snapRootMotionPrev; // 无论正常收尾还是被打断都必须还原（否则永久丢失根运动）
        EndSnapPassThrough();
        if (aborted && attackSnapDebugLog) Debug.Log("[AttackSnap] 吸附被打断：放弃本次起手");
    }

    /// <summary>外部打断（受击/闪避/组件禁用）：停协程并还原碰撞解耦（幂等）。</summary>
    private void CancelAttackSnap()
    {
        if (!isAttackSnapping) return;
        if (attackSnapRoutine != null) StopCoroutine(attackSnapRoutine);
        FinishAttackSnap(true);
    }

    /// <summary>
    /// 索敌：优先锁定目标（归一到 BOSS 根），否则场上最近的 BOSS；返回 null = 不吸附。
    /// 死亡 BOSS 跳过；距离口径 = 玩家位置 → BOSS 范围（CharacterController 胶囊表面）。
    /// </summary>
    private Transform FindAttackSnapBoss(out CharacterController bossCC)
    {
        bossCC = null;
        Transform best = null;
        float bestSurface = attackSnapRange;

        if (targeting == null) targeting = GetComponent<TargetingSystem>();
        if (targeting != null && targeting.HasTarget)
        {
            Transform a = NormalizeBossAnchor(targeting.CurrentTarget);
            ConsiderSnapCandidate(a, ref best, ref bestSurface, ref bossCC);
        }

        var bosses = UnityEngine.Object.FindObjectsByType<BossAIController>(FindObjectsSortMode.None);
        for (int i = 0; i < bosses.Length; i++)
        {
            var ai = bosses[i];
            if (ai == null) continue;   // 不看 AI 是否启用：演出/压制期 BOSS 组件可能被禁用，仍应是可吸附目标
            var h = ai.GetComponentInChildren<Script.Base.BattleAttribute.Health>(true);
            if (h != null && h.IsDead()) continue;
            ConsiderSnapCandidate(ai.transform, ref best, ref bestSurface, ref bossCC);
        }
        return best;
    }

    /// <summary>候选 BOSS：比当前最优更近（表面距离）则替换（同时带出它的范围胶囊）。</summary>
    private void ConsiderSnapCandidate(Transform anchor, ref Transform best, ref float bestSurface, ref CharacterController bestCC)
    {
        if (anchor == null) return;
        var cc = ResolveBodyCapsule(anchor);
        float d = cc != null
            ? BodySurfaceDistance(cc, transform.position)
            : Vector3.Distance(transform.position, anchor.position);
        if (d <= bestSurface)
        {
            bestSurface = d; best = anchor; bestCC = cc;
        }
    }

    /// <summary>属性组件宿主 → 战斗锚点：优先带 BossAIController 的物体，否则取根（与处决/大招同口径）。</summary>
    private static Transform NormalizeBossAnchor(Transform t)
    {
        if (t == null) return null;
        var ai = t.GetComponentInParent<BossAIController>();
        return ai != null ? ai.transform : t.root;
    }

    /// <summary>找 BOSS 绑定的 CharacterController（自身 → 父级 → 子级）；顺带排除玩家自己的胶囊。</summary>
    private CharacterController ResolveBodyCapsule(Transform anchor)
    {
        if (anchor == null) return null;
        var cc = anchor.GetComponent<CharacterController>();
        if (cc == null) cc = anchor.GetComponentInParent<CharacterController>();
        if (cc == null) cc = anchor.GetComponentInChildren<CharacterController>(true);
        if (cc != null && (cc.transform == transform || cc.transform.IsChildOf(transform))) return null;
        return cc;
    }

    /// <summary>胶囊轴心（只取水平坐标）。CC 被 AI 动态禁用时包围盒会退化成零点，改用 cc.center 兜底。</summary>
    private static Vector3 BodyAxisFlat(CharacterController cc)
    {
        Vector3 c = cc.bounds.center;
        if (c.sqrMagnitude < 0.0001f) c = cc.transform.TransformPoint(cc.center);
        c.y = 0f;
        return c;
    }

    /// <summary>胶囊水平世界半径；包围盒退化时退回【局部半径 × 世界缩放】（BOSS 1.4 倍缩放 → 0.42m）。</summary>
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
    /// 玩家胶囊世界半径（米）＝ 玩家直接走到 BOSS 旁边、被物理拒绝的间距
    /// （玩家 CC 与 BOSS CC/阻挡胶囊表面接触时，玩家根节点到 BOSS 范围的距离）。
    /// 用它当落位间距下限，落点就落在「玩家本来就能站的位置」上，不会再出现
    /// 「吸附把玩家往外拽 → 玩家走回来 → 下一段又吸附」的拉锯。
    /// </summary>
    private float PlayerCapsuleWorldRadius()
    {
        if (snapPlayerCC == null) snapPlayerCC = GetComponent<CharacterController>();
        if (snapPlayerCC == null) return 0f;
        Vector3 s = snapPlayerCC.transform.lossyScale;
        return snapPlayerCC.radius * Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.z));
    }

    /// <summary>玩家位置 → BOSS 范围（胶囊）的最短距离 = |玩家 − 轴心| − 半径（进到圆内按 0 算）。</summary>
    private static float BodySurfaceDistance(CharacterController cc, Vector3 worldPos)
    {
        if (cc == null) return -1f;
        Vector3 axis = BodyAxisFlat(cc);
        float dx = worldPos.x - axis.x;
        float dz = worldPos.z - axis.z;
        return Mathf.Max(0f, Mathf.Sqrt(dx * dx + dz * dz) - BodyRadius(cc));
    }

    /// <summary>连线退化（玩家几乎站在 BOSS 轴心上）时的兜底：取 BOSS 正面方向当「BOSS → 玩家」。</summary>
    private static Vector3 FallbackBossToPlayer(Transform boss)
    {
        Vector3 d = boss != null ? -boss.forward : Vector3.back;
        d.y = 0f;
        if (d.sqrMagnitude < 0.0001f) d = Vector3.back;
        return d.normalized;
    }

    /// <summary>
    /// 吸附位移期碰撞解耦（与处决同款）：位移由 transform 直写，沿途必须停掉会推人的碰撞源，
    /// 否则角色互推会把落点顶偏/顶进 BOSS。只关「会推人」的东西（玩家 CharacterBlocker、
    /// BOSS 身上名为 BlockerCapsule 的实体胶囊、玩家 CC × BOSS 碰撞体），位移结束原样还原，
    /// 不做任何分离位移。
    /// </summary>
    private void BeginSnapPassThrough(Transform boss)
    {
        snapBoss = boss;
        if (snapBlocker == null) snapBlocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (snapBlocker != null)
        {
            snapBlockerWasEnabled = snapBlocker.enabled;
            snapBlocker.enabled = false;
        }
        if (snapPlayerCC == null) snapPlayerCC = GetComponent<CharacterController>();

        snapHiddenCapsules.Clear();
        snapIgnoredPairs.Clear();
        if (boss == null) return;

        foreach (var t in boss.GetComponentsInChildren<Transform>(true))
        {
            if (t == null || t.name != "BlockerCapsule" || !t.gameObject.activeSelf) continue;
            t.gameObject.SetActive(false);
            snapHiddenCapsules.Add(t.gameObject);
        }

        if (snapPlayerCC == null) return;
        foreach (var c in boss.GetComponentsInChildren<Collider>(true))
        {
            if (c == null || !c.enabled) continue;
            Physics.IgnoreCollision(snapPlayerCC, c, true);
            snapIgnoredPairs.Add(c);
        }
    }

    /// <summary>还原吸附位移期的碰撞解耦（原样还原，不移位任何角色）。</summary>
    private void EndSnapPassThrough()
    {
        if (snapPlayerCC != null)
        {
            foreach (var c in snapIgnoredPairs)
                if (c != null) Physics.IgnoreCollision(snapPlayerCC, c, false);
        }
        snapIgnoredPairs.Clear();

        foreach (var go in snapHiddenCapsules)
            if (go != null) go.SetActive(true);
        snapHiddenCapsules.Clear();

        // 重新启用 BOSS 的 BlockerCapsule 会丢「BOSS CC × 自己胶囊」的 IgnoreCollision 对；
        // 不立刻补回，下一帧 CC.Move 的 overlap recovery 会把 BOSS 顶上天（2026-10-23 实机）。
        if (snapBoss != null)
            Script.Base.Hitbox.CharacterBlocker.RestoreSelfIgnore(snapBoss.gameObject);
        snapBoss = null;

        if (snapBlocker != null) snapBlocker.enabled = snapBlockerWasEnabled;
    }
}