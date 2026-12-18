using UnityEngine;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 强韧度（Toughness）管理组件 — 独立 BattleAttribute 组件，挂在 BattleAttributes 物体上
    /// （与 Health/Poise 同级，Poise.cs 尾部契约约定的归位）。
    /// 冲击力/强韧度打断系统的 BOSS 侧对抗值：
    ///   impact >  toughness  → 打断当前动作并播受击动画（BossAIController.InterruptForHit）；
    ///   impact <= toughness  → 抵御。
    /// 玩家侧冲击力：普攻 1 / 突刺 3 / 大招 10。
    ///
    /// ★ 数值口径（2026-10-23 用户定案，四个格子全部按此实现）：
    ///   ① 常驻 1        ：普攻 1 > 1 不成立 ⇒ 普攻打不断；突刺 3 > 1 ⇒ 突刺能打断。
    ///   ② 常驻蓄力 1+2=3：突刺 3 > 3 不成立 ⇒ 蓄力时突刺也打不断。
    ///   ③ 失衡 0        ：普攻 1 > 0 ⇒ 失衡后**任意普攻**都能打断 BOSS 出招。
    ///   ④ 失衡蓄力 0+2=2：普攻 1 > 2 不成立 ⇒ 普攻打不断；突刺 3 > 2 ⇒ 突刺能打断蓄力招式。
    ///   基础值由 BossAIController 在失衡触发/失衡结束/受击/压制等边沿归位；
    ///   蓄力加成由 FocusR_Start 动画事件 OnToughness 施加、FocusR_Attack02/08 清空。
    ///   空中攻击另有一份覆盖值（BossAirAttackController.airAttackToughness = 10）。
    /// </summary>
    public class BossToughness : MonoBehaviour
    {
        [Header("强韧度配置")]
        [Tooltip("① 常驻基础强韧度（默认 1）：普攻冲击力 1 打不断（1>1 不成立）；突刺冲击力 3 能打断（3>1）。\n在哪里配置：场景 GreatSword Boss → BattleAttributes 物体的 BossToughness 组件")]
        [SerializeField] private float defaultToughness = 1f;

        [Tooltip("③ 失衡期基础强韧度（默认 0）：普攻冲击力 1 > 0 ⇒ 失衡后任意普攻都能打断 BOSS 出招。\n在哪里配置：同上（BossToughness 组件）")]
        [SerializeField] private float imbalanceToughness = 0f;

        [Tooltip("②④ 蓄力招式的强韧度加成（默认 2，由 FocusR_Start 动画事件 OnToughness 施加）：\n常驻 1+2=3 ⇒ 突刺(3)也打不断；失衡 0+2=2 ⇒ 普攻(1)打不断、突刺(3)能打断蓄力招式。\n在哪里配置：同上（BossToughness 组件）")]
        [SerializeField] private float chargeBonusToughness = 2f;

        private float baseToughness;
        private float bonusToughness;

        /// <summary>当前强韧度（打断判定读这个值 = 基础 + 招式加成）。</summary>
        public float CurrentToughness => baseToughness + bonusToughness;

        /// <summary>① 常驻基础值（Inspector 可读，供外部归一化用）。</summary>
        public float DefaultToughness => defaultToughness;

        /// <summary>③ 失衡期基础值。</summary>
        public float ImbalanceToughness => imbalanceToughness;

        /// <summary>②④ 蓄力加成值。</summary>
        public float ChargeBonusToughness => chargeBonusToughness;

        private void Awake()
        {
            ResetToDefault();
        }

        /// <summary>直接设置基础强韧度（空中 10 等特殊覆盖用）；同时清空招式加成。</summary>
        public void SetToughness(float value)
        {
            baseToughness = value;
            bonusToughness = 0f;
        }

        /// <summary>归位到常驻值（失衡结束 / 被打断受击 / 压制释放后的常态）。</summary>
        public void ResetToDefault()
        {
            SetToughness(defaultToughness);
        }

        /// <summary>归位到失衡期值（失衡触发的两个入口调用）。</summary>
        public void SetToImbalance()
        {
            SetToughness(imbalanceToughness);
        }

        /// <summary>按当前是否失衡归位（压制释放、空中落地这类「要恢复成常态但可能还在失衡窗口」的地方用）。</summary>
        public void SyncToState(bool imbalanced)
        {
            SetToughness(imbalanced ? imbalanceToughness : defaultToughness);
        }

        /// <summary>设置招式附加强韧度（叠加在基础值上）。</summary>
        public void SetBonus(float value)
        {
            bonusToughness = value;
        }

        /// <summary>清空招式加成（释放段 / 归位）。</summary>
        public void ClearBonus()
        {
            bonusToughness = 0f;
        }

        /// <summary>施加蓄力加成（chargeBonusToughness，默认 +2）。</summary>
        public void ApplyChargeBonus()
        {
            bonusToughness = chargeBonusToughness;
        }
    }
}
