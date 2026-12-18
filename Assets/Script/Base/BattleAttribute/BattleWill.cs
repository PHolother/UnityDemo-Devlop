using UnityEngine;
using UnityEngine.Events;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 战意值管理组件（BattleWill）— 战斗唯一货币，"一切交互通向战意"。
    /// 规则（2026-09-27 设计定案）：
    /// - 上限 200（两层各 100%）：100% 可触发战意凌然，200% 绝招强化档
    /// - 双层衰退：0~100 区间按 decayRateLow 每秒流失，100~200 区间按 decayRateHigh 流失
    ///   （第二层漏得更快 = 憋强化绝招的漏血压力；无交互自然消退也由本规则覆盖）
    /// - 获取：普攻命中 AddHitGain / 突刺命中（含反制 ×1.5）CombatHandler / 招架·格挡 / 处决
    ///   ⚠ AddBreakGain 自 2026-10-22 起**不接线**（见方法注释）
    /// - 消耗：绝招 ConsumeAll（必扣当前全部）/ 破防技 ConsumeWill
    /// - 参数全部由 PlayerConfig.xlsx 的 PlayerBattleWill 表配置（PlayerConfigApplier 字段名匹配）
    /// - 战意凌然相关参数（burst 系/hitStaminaRefund）本组件只存值，
    ///   行为在战意凌然状态机（任务5）接线
    /// - burstSpeedMultiplier = 凌然期「移速 + 攻速」统一倍率，由 PlayerMove / PlayerAttack 直接读取
    /// - 大招（绝招）相关参数已迁到 PlayerConfig.xlsx 的 PlayerUlt 表
    /// </summary>
    public class BattleWill : MonoBehaviour
    {
        [Header("战意上限")]
        [Tooltip("战意上限（两层各 100）")]
        public float maxWill = 200f;

        [Header("衰退（每秒，始终生效）")]
        [Tooltip("0~100 区间每秒衰退")]
        public float decayRateLow = 1f;
        [Tooltip("100~200 区间每秒衰退（第二层更快）")]
        public float decayRateHigh = 3f;

        [Header("获取")]
        [Tooltip("普攻命中战意")]
        public float gainPerHitNormal = 15f;
        [Tooltip("⚠ 未接线（2026-10-22 作废）：原「破防/打断战意（大额）」。突刺打断 BOSS 攻击/打断 BOSS 防御（破防）" +
                 "统一由 CombatHandler 的 counter 走 skillWillGain × skillCounterWillMul（1.5），不再额外加这一份，否则同一次命中拿两份战意")]
        public float gainPerBreak = 40f;
        [Tooltip("挨打痛悟战意（小额）")]
        public float gainPerHurt = 4f;

        [Header("战意凌然（预留，行为在状态机任务接线）")]
        [Tooltip("凌然期增伤百分比（50 = +50%）")]
        public float burstAttackBuff = 50f;
        [Tooltip("战意凌然期的【移动速度 + 攻击速度】统一加速倍率（1.3 = ×1.3）。\n" +
                 "口径：战意 ≥100% 时，PlayerMove 移动速度与 PlayerAttack 攻击动画 speed 都直接乘以本值；\n" +
                 "取值即最终倍率本身（1.3 就是 1.3 倍，不要再写成 130）。\n" +
                 "★ 调节位置：Config/PlayerConfig.xlsx → PlayerBattleWill 表 → burstSpeedMultiplier")]
        public float burstSpeedMultiplier = 1.3f;
        [Tooltip("凌然期命中返还体力比例（50 = 返还该段消耗的 50%）")]
        public float hitStaminaRefund = 50f;
        [Tooltip("绝招扣除当前战意百分比（100 = 必扣全部）")]
        public float ultCostRatio = 100f;

        // 当前战意
        private float currentWill;

        [Header("Debug")]
        [Tooltip("无限大招测试（固定 200%）：开局战意直接充满，消耗后当帧回满（跳过攒战意过程，快速反复放大招）")]
        [SerializeField] private bool debugInfiniteUltimateSkill = false;

        [Tooltip("固定战意 100% 测试：开局直接到凌然线（100%），不衰退、消耗后当帧补回 100（可反复触发战意凌然，但攒不满绝招）")]
        [SerializeField] private bool debugFixedWill100 = false;

        [Tooltip("大招位置探针：按R的发动点放红立方、算出的收尾落点放绿立方（1x1x1、无碰撞），用肉眼比对玩家到底停在哪儿")]
        [SerializeField] private bool debugUltimateSkillLocation = true;
        public bool DebugUltimateSkillLocation => debugUltimateSkillLocation;

        // 战意变化事件（传变化量，负=衰退/消耗，正=获取）
        private UnityEvent<float> onWillChanged = new UnityEvent<float>();
        public UnityEvent<float> OnWillChanged => onWillChanged;

        private void Awake()
        {
            currentWill = 0f; // 战意从 0 开始：第一刀才涨
            if (DebugFixedWill >= 0f) currentWill = DebugFixedWill; // Debug：开局直接到固定档位
        }

        /// <summary>
        /// Debug 固定战意档位：200%（debugInfiniteUltimateSkill）优先于 100%（debugFixedWill100）；
        /// 两者都关闭时返回 -1，表示不干预正常战意流程。
        /// </summary>
        private float DebugFixedWill => debugInfiniteUltimateSkill ? maxWill : (debugFixedWill100 ? 100f : -1f);

        private void Update()
        {
            // Debug：固定战意档位——不衰退、消耗后当帧回满
            // （200%：R 键随时可再放大招；100%：可反复触发战意凌然，但攒不满绝招）
            float debugFixedWill = DebugFixedWill;
            if (debugFixedWill >= 0f)
            {
                if (!Mathf.Approximately(currentWill, debugFixedWill))
                {
                    float prevDbg = currentWill;
                    currentWill = debugFixedWill;
                    onWillChanged.Invoke(currentWill - prevDbg);
                }
                return;
            }

            // 200% 封顶：气势圆满，冻结不再漏
            if (currentWill >= maxWill) return;
            if (currentWill <= 0f) return;

            // 分层衰退：两段各自按所处区间的速率流失，100 是保底节点。
            // 0~100 段按 decayRateLow（当前配置 0=不漏）；100~200 段按 decayRateHigh 漏，
            // 但只漏超出 100 的部分——第一层攒下的战意不会被第二层的高速衰退吃掉。
            float prev = currentWill;
            if (currentWill > 100f)
            {
                currentWill = Mathf.Max(100f, currentWill - decayRateHigh * Time.deltaTime);
            }
            else if (decayRateLow > 0f)
            {
                currentWill = Mathf.Max(0f, currentWill - decayRateLow * Time.deltaTime);
            }

            float change = currentWill - prev;
            if (Mathf.Abs(change) > 0.001f)
            {
                onWillChanged.Invoke(change);
            }
        }

        /// <summary>普攻命中（由命中处理链路调用）。</summary>
        public void AddHitGain()
        {
            AddWill(gainPerHitNormal);
        }

        /// <summary>
        /// 破防/打断（大额）——⚠ 2026-10-22 用户定稿：**不再接线**。
        /// 突刺打断 BOSS 攻击动作、或打断 BOSS 防御（破防）都算「攻击时打断」，由 CombatHandler 在同一处
        /// 结算 skillWillGain × skillCounterWillMul（1.5）；再叠这一份就成了同一次命中给两份战意。
        /// 方法保留只为不破坏既有序列化/反射匹配，不要在命中链路里调用它。
        /// </summary>
        public void AddBreakGain()
        {
            AddWill(gainPerBreak);
        }

        /// <summary>挨打痛悟（小额，由玩家受击链路调用）。</summary>
        public void AddHurtGain()
        {
            AddWill(gainPerHurt);
        }

        /// <summary>通用获取入口。</summary>
        public void AddWill(float amount)
        {
            if (amount <= 0f) return;
            float prev = currentWill;
            currentWill = Mathf.Min(maxWill, currentWill + amount);
            float change = currentWill - prev;
            if (change > 0.001f)
            {
                onWillChanged.Invoke(change);
            }
        }

        /// <summary>
        /// 消耗战意（破防技等）。不足时返回 false（调用方可不执行）。
        /// </summary>
        public bool ConsumeWill(float amount)
        {
            if (amount <= 0f) return false;
            if (currentWill < amount) return false;

            float prev = currentWill;
            currentWill -= amount;
            onWillChanged.Invoke(currentWill - prev);
            return true;
        }

        /// <summary>清空全部战意（绝招"必扣当前全部"）。</summary>
        public void ConsumeAll()
        {
            if (currentWill <= 0f) return;
            float prev = currentWill;
            currentWill = 0f;
            onWillChanged.Invoke(currentWill - prev);
        }

        /// <summary>
        /// 调试选项「玩家常驻满战意」入口：等价于 debugInfiniteUltimateSkill（固定 200%、不衰退、
        /// 消耗后当帧回满）。关掉时把控制权还给正常衰退/获取流程，不残留任何状态。
        /// </summary>
        public void SetDebugForceFullWill(bool on)
        {
            debugInfiniteUltimateSkill = on;
        }

        public float GetCurrentWill() => currentWill;
        public float GetMaxWill() => maxWill;
        /// <summary>第一层进度 0~1（0~100 段）。</summary>
        public float GetLayer1Ratio() => Mathf.Clamp01(currentWill / 100f);
        /// <summary>第二层进度 0~1（100~200 段）。</summary>
        public float GetLayer2Ratio() => Mathf.Clamp01((currentWill - 100f) / 100f);
        /// <summary>是否达到战意凌然触发线（≥100%）。</summary>
        public bool CanBurst() => currentWill >= 100f;
        /// <summary>是否达到绝招门槛（≥200% 满层）。</summary>
        public bool CanUltimate() => currentWill >= maxWill - 0.5f;
    }
}
