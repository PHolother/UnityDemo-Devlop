using UnityEngine;
using Script.Base.Interface.Battle;

/// <summary>
/// 战斗事件处理器
/// 接收HitboxController的OnHit事件，处理伤害应用、音效、卡肉、镜头摇晃
/// 挂载在 Player 上
/// </summary>
public class CombatHandler : MonoBehaviour
{
    [Header("音效引用")]
    [Tooltip("命中音效")]
    public AudioClip hitSound;

    [Header("卡肉配置")]
    [Tooltip("卡肉持续时间（秒）")]
    public float hitStopDuration = 0.08f;

    [Header("镜头摇晃配置")]
    [Tooltip("命中时镜头摇晃强度倍率（1=默认强度）")]
    public float cameraShakeIntensity = 1f;
    [Tooltip("格挡成功镜头摇晃倍率（相对 cameraShakeIntensity，0.3=30%；招架/破防保持全幅）")]
    public float blockShakeScale = 0.3f;

    [Header("引用")]
    [Tooltip("镜头摇晃控制器（留空则自动查找 Player Camara）")]
    [SerializeField] private CameraShakeController cameraShakeController;

    [Header("失衡（削韧）")]
    [Tooltip("每段普攻命中附加的失衡值。配置位置：Config/PlayerConfig.xlsx → PlayerAttack 表的 attackPoiseDamage" +
             "（表键与字段同名，PlayerConfigApplier 反射直接匹配；xlsx 值优先，Inspector 值仅作兜底）")]
    public float attackPoiseDamage = 10f;
    [Tooltip("绝招命中附加的失衡值（由 Config/PlayerConfig.xlsx → PlayerUlt 表的 ultPoiseDamage 配置）")]
    public float ultPoiseDamage = 40f;

    private PlayerGuardController guard;

    private void Start()
    {
        if (cameraShakeController == null)
        {
            var cameraObj = GameObject.Find("Player Camara");
            if (cameraObj != null)
                cameraShakeController = cameraObj.GetComponent<CameraShakeController>();
        }
        guard = GetComponent<PlayerGuardController>();
    }

    /// <summary>
    /// HitboxController的OnHit事件绑定此方法
    /// 参数：attacker, battleAttribute, targetRoot, damage
    /// 仅走「非刀气」命中链（刀气命中由 BossBladeProjectile 调 HandleHitEx(..., true)）。
    /// </summary>
    public void HandleHit(GameObject attacker, GameObject battleAttribute, GameObject target, int damage)
    {
        HandleHitEx(attacker, battleAttribute, target, damage, false);
    }

    /// <summary>
    /// 命中处理本体（HandleHit 与刀气命中共用，签名不能变的是上面的 HandleHit——UnityEvent 仍绑它）。
    /// 刀气与剑刃走**完全相同**的受击/格挡/招架职责：
    ///   · 未防住 → 正常受击：扣血 + 播受击动画 + 受击硬直；
    ///   · 格挡成功 → 格挡事件：不扣血、不播受击、掉体力、播格挡反应；
    ///     （例外：刀气是穿甲攻击，guardChipDamage > 0 时格挡成功仍扣这份穿甲伤害——只出红晕，不播受击）
    ///   · 招架 → 招架事件：不扣血、掉体力、播招架反应（刀气额外由 BossBladeProjectile 反弹）。
    /// fromBladeWave 只传给格挡裁决用于「招架时跳过 20 削韧」：反弹刀气的 50 伤害 + 70 失衡由
    /// BossBladeProjectile 结算，避免与招架自身的削韧双算（玩家侧的受击/格挡/招架逻辑不做任何特判）。
    /// 返回本次防御裁决：Fail = 未防住（走原受击链）；Parry/Block/Broken = 已防住。
    /// guardChipDamage &gt; 0：穿甲伤害——格挡成功（Block）时仍结算这一份血（只出红晕，不播受击）。
    /// 目前只有 BOSS 刀气用（BossSkills 「格挡穿甲伤害」→ BossBladeProjectile → 这里）。
    /// </summary>
    public PlayerGuardController.GuardVerdict HandleHitEx(GameObject attacker, GameObject battleAttribute, GameObject target, int damage, bool fromBladeWave, int guardChipDamage = 0)
    {
        DamageProbe("HandleHit 进入 attacker=" + attacker.name + " target=" + target.name + " damage=" + damage);

        // 0. 受击无敌帧（i-frame）：玩家在受击后的 invincibleDuration（默认 0.8s）内，整次命中直接忽略——
        //    不扣血、不进受击、不加痛悟（战意），也不出卡肉/镜头/命中音（"打到了但没反应"，
        //    而不是"有反馈却不掉血"的假命中）。必须放在格挡裁决/AddHurtGain/ApplyDamage 之前。
        //    Health.TakeDamage 里还有 IDamageImmune 兜底，覆盖绕过本方法的直连伤害路径（脚本直接调 Health 等）。
        if (target == gameObject && attacker != gameObject)
        {
            var hurtImmunity = target.GetComponentInChildren<PlayerHurtController>();
            if (hurtImmunity != null && hurtImmunity.IsInvincible)
            {
                DamageProbe("HandleHit 命中被受击无敌帧忽略 damage=" + damage);
                return PlayerGuardController.GuardVerdict.Fail;
            }
        }

        // 0. 受击方向暂存：判断正面/背面受击（玩家受击动画选择用）。
        //    attacker 为攻击者根物体，target 为受击根物体（玩家）。
        if (attacker != null && target != null)
        {
            var hurtCtrl = target.GetComponentInChildren<PlayerHurtController>();
            if (hurtCtrl != null)
            {
                hurtCtrl.SetHitDirection(attacker.transform.position);
            }
        }

        // 0.2 格挡/招架/破防裁决（红线①先改判后结算：必须在下面的 AddHurtGain 与 ApplyDamage 之前，
        //     成功分支不扣血、不触发 OnHealthChanged/受击链、不加痛悟——防痛悟双算）。
        //     优先级短路：招架 > 格挡成功 > 破防 > 受击；失败走原受击链零改动。
        if (target == gameObject && attacker != gameObject && guard != null)
        {
            var verdict = guard.AdjudicateHit(attacker, battleAttribute, damage, fromBladeWave);
            BattleLog.Mark("GUARD_" + verdict, "dmg=" + damage + (fromBladeWave ? " blade" : ""));   // 探针：招架/格挡/破防/未防住
            if (verdict != PlayerGuardController.GuardVerdict.Fail)
            {
                DamageProbe("HandleHit 防御裁决=" + verdict + "（伤害 0，跳过结算）");
                // 防御分支保留命中反馈尾部：卡肉/镜头晃（格挡手感三件套）。
                // 音效已改由 PlayerGuardController 在判定出 verdict 的分支里播放（招架/格挡/破防三种音），
                // 这里不再播原始命中声，否则「呲 + 金属」双响。
                // 抖动幅度按裁决区分：招架/破防=与攻击命中同款全幅（cameraShakeIntensity）；
                // 格挡成功=blockShakeScale 弱化（0.3=30%），与招架在打击感上拉开层级。
                if (HitstopManager.Instance != null)
                    HitstopManager.Instance.TriggerHitstop(hitStopDuration);
                if (cameraShakeController != null)
                {
                    bool softBlock = verdict == PlayerGuardController.GuardVerdict.Block;
                    cameraShakeController.TriggerShake(cameraShakeIntensity * (softBlock ? blockShakeScale : 1f));
                }
                // 防御分支到此为止：不扣血、不进受击；格挡/招架的体力与动画已在 AdjudicateHit 里处理。
                // 穿甲（2026-10-25 用户定案）：刀气被格挡成功也要吃固定穿甲伤害。
                // 只走 Health.TakeChipDamage —— 扣血 + 受伤红晕，不播受击动画、不进硬直、不上无敌帧、不打断格挡。
                if (verdict == PlayerGuardController.GuardVerdict.Block && guardChipDamage > 0)
                    ApplyChipDamage(target, guardChipDamage);
                return verdict; // Parry 由刀气脚本负责反弹（50 伤害 + 70 失衡），这里只返回裁决
            }
        }

        // 0.5 战意/削韧/打断（高频交互循环核心）：
        //     自己发起的攻击命中 → 战意获取 + 对目标附加失衡值 + 冲击力/强韧度打断判定；
        //     战意凌然期（will≥100）命中返还该段体力消耗的 50%；
        //     自己被打 → 痛悟（挨打小额战意，"主动挨打能赚，站着不动是输"）。
        var will = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>();
        if (attacker == gameObject)
        {
            // 冲击力：攻击侧写入 BattleAttributes（普攻每刀 0/突刺 3/大招 10），命中侧读取
            float impact = 0f;
            if (battleAttribute != null)
            {
                var ba = battleAttribute.GetComponent<Script.Base.BattleAttribute.BattleAttributes>();
                if (ba != null) impact = ba.GetAttackImpact();
            }

            var skill = GetComponent<PlayerSkill>();
            var bossAI = target != null
                ? target.GetComponent<BossAIController>() ?? target.GetComponentInChildren<BossAIController>()
                : null;

            // 反制（=「攻击时打断」）判定 —— 2026-10-22 口径：
            //   ① 攻击动作中：前摇/蓄力/释放/收招均算（状态未切走即算），且 BOSS 未被压制；
            //   ② 防御中：突刺冲击力 3 > BOSS 默认强韧度 1 ⇒ 这一击必然走到
            //      BossAIController.InterruptForHit 的破防分支（BreakDefense）＝盾被打断。
            //      用户定案：**打断 BOSS 防御算「打断 BOSS 攻击」的特例**，同样算攻击时打断，
            //      因此走完全相同的 ×1.5（战意/伤害/削韧）——但**不再额外给一份破防战意**
            //      （BattleWill.AddBreakGain / gainPerBreak 保持不接线，否则同一次命中拿两份战意）。
            var bossDefCtrl = bossAI != null ? bossAI.GetComponent<BossDefenseController>() : null;
            bool hitDuringAttack = bossAI != null && bossAI.IsInAttackAction;
            bool hitWhileDefending = bossDefCtrl != null && bossDefCtrl.IsInDefenseState();
            bool counter = bossAI != null && skill != null && skill.IsSkillActive
                           && !bossAI.IsSuppressed && (hitDuringAttack || hitWhileDefending);
            if (skill != null && skill.IsSkillActive)
                DamageProbe("突刺反制判定：攻击中=" + hitDuringAttack + " 防御中=" + hitWhileDefending
                            + " 压制=" + (bossAI != null && bossAI.IsSuppressed) + " ⇒ counter=" + counter);

            // 战意：突刺按表值 skillWillGain（基础 10；命中即算反制时 ×skillCounterWillMul，表值 1.5），
            // 普攻走常规命中回意。突刺命中 BOSS 防御（破防）也算反制 ⇒ 同样 ×1.5，不再有额外的破防战意。
            if (will != null)
            {
                if (skill != null && skill.IsSkillActive)
                    will.AddWill(skill.SkillWillGain * (counter ? skill.SkillCounterWillMul : 1f));
                else
                    will.AddHitGain();
            }

            var targetPoise = target != null ? target.GetComponentInChildren<Script.Base.BattleAttribute.Poise>() : null;
            if (targetPoise != null)
            {
                // 削韧分档：绝招(40) > 突刺(表值，反制 ×1.5) > 普攻(表值)——按当前演出状态选择。
                // 削满即触发失衡：无条件、无视强韧度（蓄力中削满照样失衡，裁决1）
                var ultForPoise = GetComponent<PlayerUltimateSkill>();
                float pd = attackPoiseDamage;
                if (ultForPoise != null && ultForPoise.IsUltimateActive) pd = ultPoiseDamage;
                else if (skill != null && skill.IsSkillActive)
                    pd = skill.skillPoiseDamage * (counter ? skill.SkillCounterPoiseMul : 1f);
                targetPoise.AddPoiseDamage(pd);
            }

            // 凌然期命中回体：返还"最近一刀"体力消耗的 hitStaminaRefund%（挥空无命中不回）
            if (will != null && will.CanBurst())
            {
                var atk = GetComponent<PlayerAttack>();
                var stam = GetComponentInChildren<Script.Base.BattleAttribute.Stamina>();
                if (atk != null && stam != null)
                {
                    stam.RestoreStamina(atk.LastStaminaCost * will.hitStaminaRefund / 100f);
                }
            }

            // 反制伤害加成在结算前应用（削韧/冲击力发生在 ApplyDamage 之前的结算侧，天然绕过防御）
            if (counter) damage = Mathf.RoundToInt(damage * skill.SkillCounterDamageMul);

            // 统一打断入口：BOSS 侧内部分派失衡/破防/受击（含本次命中刚触发失衡的情况——
            // AddPoiseDamage 里已触发，这里读到的 IsImbalanced 已为 true，失衡优先只播受击）
            if (bossAI != null)
                bossAI.InterruptForHit(attacker.transform.position, impact);
        }
        else
        {
            if (will != null) will.AddHurtGain();
        }

        // 1. 应用伤害到目标
        ApplyDamage(target, damage);

        // 2. 播放命中音效：
        //    ① BOSS 举盾被**破防**（技能冲击力 > 强韧度、直破防御）→ 破防音（无素材则静音），**不播格挡音**
        //       —— 用户 2026-10-22：技能打在防御上就是直接破防，播格挡音是错的；
        //    ② BOSS 举盾接住（IDamageDefender 免伤）→ 金属格挡音并抑制「呲」声；
        //    ③ 其余 → 播「呲」声，玩家砍中=原调、玩家被打=降调（方向靠音高区分）。
        //    注意①②互斥且①优先：破防那一帧 TryDefend 可能仍判「防御中」（动画还没切走），
        //    两边标记会同时存在，所以先读破防标记并把防御标记一起清掉。
        var bossDefense = target != null ? target.GetComponent<BossDefenseController>() : null;
        bool guardBroken = bossDefense != null && bossDefense.ConsumeBreakEvent();
        if (guardBroken)
        {
            if (bossDefense != null) bossDefense.ConsumeDefendEvent(); // 清掉同帧的格挡标记，防止下一次命中错播
            var audio = Script.Audio.AudioManager.Get();
            if (audio != null) audio.PlayGuardBreak();
        }
        else if (bossDefense != null && bossDefense.ConsumeDefendEvent())
        {
            var audio = Script.Audio.AudioManager.Get();
            if (audio != null) audio.PlayGuardBlock(true);
        }
        else
        {
            PlayHitSound(attacker == gameObject);
        }

        // 3. 触发卡肉（裁决4：卡肉与目标状态无关——失衡中命中与常态完全一致，不做修正）
        if (HitstopManager.Instance != null)
            HitstopManager.Instance.TriggerHitstop(hitStopDuration);

        // 4. 触发镜头摇晃
        if (cameraShakeController != null)
            cameraShakeController.TriggerShake(cameraShakeIntensity);

        return PlayerGuardController.GuardVerdict.Fail;
    }

    /// <summary>
    /// 穿甲伤害结算（格挡成功仍扣的那一份）：走 <see cref="Health.TakeChipDamage"/>，
    /// 不发受击反应（不播受击动画/硬直/无敌帧），只发血条变化与受伤红晕。
    /// </summary>
    private void ApplyChipDamage(GameObject target, int damage)
    {
        if (target == null || damage <= 0) return;
        var h = target.GetComponentInChildren<Script.Base.BattleAttribute.Health>();
        if (h == null)
        {
            DamageProbe("穿甲伤害：目标没有 Health，跳过 target=" + target.name);
            return;
        }
        bool ok = h.TakeChipDamage(damage);
        DamageProbe("穿甲伤害 target=" + target.name + " damage=" + damage + " 结算=" + ok);
    }

    /// <summary>
    /// 对目标应用伤害
    /// </summary>
    private void ApplyDamage(GameObject target, int damage)
    {
        IDamageable damageable = target.GetComponentInChildren<IDamageable>();
        DamageProbe("ApplyDamage target=" + target.name + " damage=" + damage + " 找到IDamageable=" + (damageable != null ? ((MonoBehaviour)damageable).gameObject.name : "NULL"));
        if (damageable != null)
        {
            bool ok = damageable.TakeDamage(damage);
            DamageProbe("TakeDamage 返回=" + ok);
            return;
        }

        target.SendMessage("TakeDamage", damage, SendMessageOptions.DontRequireReceiver);
        DamageProbe("SendMessage TakeDamage fallback");
    }

    /// <summary>
    /// 伤害链路探针（临时）：写项目根 ProbeLogs/damage_chain_log.txt（避免 Temp 被清）。
    /// </summary>
    private void DamageProbe(string msg)
    {
        try
        {
            string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
            string dir = System.IO.Path.Combine(root, "ProbeLogs");
            System.IO.Directory.CreateDirectory(dir);
            string path = System.IO.Path.Combine(dir, "damage_chain_log.txt");
            System.IO.File.AppendAllText(path, "t=" + Time.time.ToString("0.000") + " " + msg + System.Environment.NewLine);
        }
        catch (System.Exception) { }
    }

    /// <summary>
    /// 播放命中音效
    /// </summary>
    private void PlayHitSound(bool playerAttacking)
    {
        if (hitSound != null)
        {
            AudioSource.PlayClipAtPoint(hitSound, transform.position);
            return;
        }
        var audio = Script.Audio.AudioManager.Get();
        if (audio != null) audio.PlayHitCut(playerAttacking);
    }
}
