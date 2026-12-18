using UnityEngine;
using UnityEngine.Events;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 失衡值（Poise/削韧）管理组件 — 挂在 BattleAttributes 物体上（与 Health 同级）。
    /// 规则：
    /// - 受到削韧伤害（AddPoiseDamage）累积，参数由 BossConfig.xlsx BossBase 配置
    /// - 未失衡时失衡值不衰减，只在被打失衡、失衡期结束时一次性重置
    /// - 累积满 → 触发 OnImbalance（BOSS AI 订阅进入失衡无法行动），失衡期间保持满值，
    ///   同时立刻开始失衡倒计时（imbalanceDuration，与伤害无关）
    /// - 倒计时可暂停（PauseImbalanceCountdown，如玩家大招压制 BOSS 期间），
    ///   恢复后走完剩余时间 → 失衡结束、失衡值重置
    /// - 失衡条 UI 语义=剩余稳定度（满=稳定）：常态满条、削韧按比例扣条；
    ///   失衡期用 GetImbalanceRemainingRatio 从空充回满（同步暂停）
    /// - 处决机会（可被处决次数）：失衡值累积满（失衡触发）时 +1；失衡结束、失衡条恢复为满时
    ///   重置 0；玩家每次处决消耗 1（ConsumeExecution）。玩家侧 PlayerExecution 按次数索敌。
    /// - 【2026-10-18 用户口径】宿主死亡后失衡条不再恢复：倒计时永久冻结、不复位、不触发
    ///   失衡结束事件（否则条会从空充回满）；同时把可被处决次数清零（尸体不再可处决）。
    ///   宿主复活（showcase RestoreHealth）自动解冻。
    /// </summary>
    public class Poise : MonoBehaviour
    {
        [Header("失衡值配置")]
        [Tooltip("失衡值上限（BossConfig.xlsx BossBase 的 poiseMax）")]
        public float maxPoise = 100f;

        [Tooltip("死亡后冻结失衡条：宿主 Health 死亡时失衡倒计时/失衡条永久冻结（不再恢复、不触发失衡结束），" +
                 "同时清零可被处决次数；复活自动解冻。默认开（用户口径 2026-10-18）")]
        [SerializeField] private bool freezeOnDeath = true;

        [Tooltip("失衡持续时长（秒），失衡触发瞬间开始倒计时（imbalanceDuration 配置）")]
        public float imbalanceDuration = 10f;

        [Header("处决机会")]
        [Tooltip("可被处决次数：失衡触发（失衡值累积满）+1；失衡结束（失衡条恢复为满）重置 0；每次被处决消耗 1")]
        [SerializeField] private int executableCount;

        // 当前失衡值
        private float currentPoise;
        // 失衡中（无法行动+易伤）
        private bool imbalanced;
        // 失衡倒计时（触发时=imbalanceDuration，暂停期间不走）
        private float imbalanceTimer;
        // 倒计时暂停（大招压制 BOSS 期间）
        private bool countdownPaused;

        // 死亡冻结（宿主 Health 判定；同一 BattleAttributes 物体上）
        private Health health;
        private bool frozenByDeath;

        // 事件
        private UnityEvent<float> onPoiseChanged = new UnityEvent<float>();
        private UnityEvent onImbalance = new UnityEvent();
        private UnityEvent onImbalanceEnd = new UnityEvent();
        public UnityEvent<float> OnPoiseChanged => onPoiseChanged;
        public UnityEvent OnImbalance => onImbalance;
        /// <summary>失衡结束（失衡条恢复为满、可被处决次数已重置）事件。</summary>
        public UnityEvent OnImbalanceEnd => onImbalanceEnd;

        /// <summary>是否处于失衡中（无法行动+易伤窗口判定用）。</summary>
        public bool IsImbalanced => imbalanced;

        private void Awake()
        {
            // 死亡冻结用：Poise 与 Health 同挂 BattleAttributes 物体（找不到再往父链找）
            health = GetComponent<Health>();
            if (health == null) health = GetComponentInParent<Health>();
        }

        private void Update()
        {
            UpdateDeathFreeze();
            if (frozenByDeath) return;

            // 失衡倒计时：与伤害无关，触发即走；压制期间暂停。
            // 失衡值本身在失衡期间保持满值，倒计时走完才一次性重置（失衡条 UI 同步退条）。
            if (!imbalanced || countdownPaused) return;

            imbalanceTimer -= Time.deltaTime;
            if (imbalanceTimer <= 0f)
            {
                EndImbalance();
                currentPoise = 0f;
                // 失衡条恢复为满（失衡结束）：可被处决次数重置 0
                executableCount = 0;
                onPoiseChanged.Invoke(-maxPoise);
                onImbalanceEnd.Invoke();
            }
        }

        /// <summary>
        /// 附加削韧伤害（玩家每段攻击命中、绝招都走这里）。
        /// 累积到上限触发 OnImbalance 并清空，同时开始失衡倒计时。
        /// </summary>
        public void AddPoiseDamage(float amount)
        {
            if (frozenByDeath) return;   // 宿主已死亡：尸体不再累积/触发失衡
            if (amount <= 0f || imbalanced) return;

            float prev = currentPoise;
            currentPoise = Mathf.Min(maxPoise, currentPoise + amount);
            onPoiseChanged.Invoke(currentPoise - prev);

            if (currentPoise >= maxPoise)
            {
                // 失衡期间保持满值不重置（失衡条 UI 用剩余时间比例退条），失衡期结束才清零
                imbalanced = true;
                imbalanceTimer = imbalanceDuration;
                executableCount++; // 失衡条满（失衡触发）：可被处决次数 +1
                onImbalance.Invoke();
                Debug.Log($"[Poise] {gameObject.name} 失衡！倒计时 {imbalanceDuration} 秒"
                    + $"（可被处决次数 {executableCount}）", this);
            }
        }

        /// <summary>
        /// 暂停失衡倒计时（玩家大招压制 BOSS 期间调用，大招结束调 Resume）。
        /// </summary>
        public void PauseImbalanceCountdown()
        {
            countdownPaused = true;
        }

        /// <summary>恢复失衡倒计时。</summary>
        public void ResumeImbalanceCountdown()
        {
            countdownPaused = false;
        }

        /// <summary>
        /// 死亡冻结（用户口径 2026-10-18：BOSS 死亡后失衡条不再恢复）：
        /// 死亡边沿 → 冻结倒计时 + 清零可被处决次数（不动失衡条视觉、不触发失衡结束事件）；
        /// 复活边沿 → 解冻，失衡条恢复由 UI 每帧轮询自然接管。
        /// </summary>
        private void UpdateDeathFreeze()
        {
            if (!freezeOnDeath || health == null) return;

            bool dead = health.IsDead();
            if (dead && !frozenByDeath)
            {
                frozenByDeath = true;
                executableCount = 0;   // 尸体不可再被处决（次数清零；失衡条保持当前显示，不恢复）
                Debug.Log("[Poise] 宿主已死亡：失衡条冻结（倒计时停住、不回满、不再可被处决）", this);
            }
            else if (!dead && frozenByDeath)
            {
                frozenByDeath = false;
                Debug.Log("[Poise] 宿主已复活：失衡条恢复更新", this);
            }
        }

        /// <summary>失衡结束：恢复行动、清空状态（失衡值已在 Update 里重置）。</summary>
        private void EndImbalance()
        {
            imbalanced = false;
            countdownPaused = false;
            Debug.Log($"[Poise] {gameObject.name} 失衡结束，恢复行动", this);
        }

        /// <summary>
        /// 失衡剩余时间比例：1 = 刚触发，0 = 失衡结束；倒计时暂停时同步冻结。
        /// 失衡条 UI 失衡期的退条显示用（倒计时即退条，视觉平滑）。
        /// </summary>
        public float GetImbalanceRemainingRatio()
            => imbalanced && imbalanceDuration > 0f ? Mathf.Clamp01(imbalanceTimer / imbalanceDuration) : 0f;

        // ===== 处决机会（可被处决次数）=====

        /// <summary>可被处决次数（玩家处决系统索敌读取：&gt;0 才可被处决）。</summary>
        public int ExecutableCount => executableCount;

        /// <summary>当前是否可被处决（次数 &gt; 0）。</summary>
        public bool CanBeExecuted => executableCount > 0;

        /// <summary>
        /// 消耗一次处决机会（玩家处决起手调用）。返回 false = 已无可处决次数（不起手）。
        /// 次数在失衡触发时 +1、失衡结束（失衡条回满）时整体重置 0，不跨失衡窗口累积。
        /// </summary>
        public bool ConsumeExecution()
        {
            if (executableCount <= 0) return false;
            executableCount--;
            return true;
        }

        public float GetCurrentPoise() => currentPoise;
        public float GetMaxPoise() => maxPoise;
        public float GetPoiseRatio() => maxPoise > 0f ? currentPoise / maxPoise : 0f;

        // ===== 强韧度（Toughness）=====
        // 强韧度是独立 BattleAttribute 组件（BossToughness，与 Health/Poise 同级挂同一物体），
        // 本组件不持有任何强韧度状态。已实现的口径（2026-10-23 用户定案）：
        // - 失衡期基础强韧度 = 0（BossToughness.imbalanceToughness）：普攻冲击力 1 > 0 ⇒ 任意普攻都能打断；
        // - 非失衡期基础强韧度 = 1（BossToughness.defaultToughness）：普攻 1 打不断、突刺 3 能打断；
        // - 蓄力招式 +2（chargeBonusToughness，由 FocusR_Start 动画事件施加）：
        //   常驻 1+2=3 ⇒ 突刺也打不断；失衡 0+2=2 ⇒ 普攻打不断、突刺能打断。
        // 挂接点：打断入口在 BossAIController.InterruptForHit，通过 IsImbalanced 查询失衡状态。
    }
}
