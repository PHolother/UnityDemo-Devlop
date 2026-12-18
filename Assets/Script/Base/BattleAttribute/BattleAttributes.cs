using UnityEngine;
using Script.Base.Interface.Battle;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 通用角色战斗属性脚本
    /// 实现IDamageProvider接口，提供伤害值
    /// 统一管理Health、Mana组件引用
    /// 适用于玩家和敌人，挂载在BattleAttribute子物体上
    /// </summary>
    public class BattleAttributes : MonoBehaviour, IDamageProvider
    {
        [Header("基础属性")]
        [Tooltip("基础攻击力")]
        public int baseDamage = 10;

        [Tooltip("攻击力加成（可通过装备、增益等修改）")]
        public int damageBonus = 0;

        [Tooltip("当前攻击段的伤害（由 PlayerAttack 按连段设置，-1=用 baseDamage）")]
        private float currentAttackDamage = -1f;

        [Tooltip("当前招式的伤害倍率（BOSS 侧由 BossSkillTable 的「伤害倍率」驱动；< =0 视为 1）。" +
                 "结算顺序：(基础/当前段伤害 + damageBonus) × 本倍率 × 战意凌然加成")]
        [SerializeField] private float currentDamageMultiplier = 1f;

        [Tooltip("当前攻击的冲击力（打断判定对抗值：普攻每刀 1、突刺 skillImpact、大招 ultimateImpact；0=永不打断）")]
        private float currentAttackImpact = 0f;

        [Header("角色引用")]
        [Tooltip("角色根物体引用（可选，用于扩展功能）")]
        public GameObject owner;

        [Header("属性组件引用")]
        [Tooltip("血量组件（在同一物体或父物体上）")]
        private Health health;

        [Tooltip("法力组件（在同一物体或父物体上）")]
        private Mana mana;

        [Tooltip("体力组件（在同一物体或父物体上）")]
        private Stamina stamina;

        [Tooltip("战意组件（在同一物体或父物体上，可选）")]
        private BattleWill battleWill;

        [Tooltip("失衡值组件（在同一物体或父物体上，可选）")]
        private Poise poise;

        // 便捷访问属性
        public Health Health => health;
        public Mana Mana => mana;
        public Stamina Stamina => stamina;
        public BattleWill BattleWill => battleWill;
        public Poise Poise => poise;

        /// <summary>
        /// 实现IDamageProvider接口。
        /// 战意凌然（will≥100）时伤害按 burstAttackBuff 百分比加成（PlayerBattleWill 表）。
        /// </summary>
        public int GetDamage()
        {
            float dmg = currentAttackDamage > 0f ? currentAttackDamage : baseDamage;
            dmg += damageBonus;
            // 招式伤害倍率（BOSS 配表 BossSkills 的「伤害倍率」；玩家侧恒为 1，不影响普攻/技能）
            if (currentDamageMultiplier > 0f) dmg *= currentDamageMultiplier;
            if (battleWill != null && battleWill.CanBurst())
            {
                dmg *= 1f + battleWill.burstAttackBuff / 100f;
            }
            return Mathf.RoundToInt(dmg);
        }

        /// <summary>
        /// 设置当前招式的伤害倍率（BOSS 侧由 BossAIController 出招时按 BossSkills 表写入）。
        /// <=0 视为 1（未配置）；每次出招都会覆盖写，天然防残留。
        /// </summary>
        public void SetDamageMultiplier(float multiplier)
        {
            currentDamageMultiplier = multiplier > 0f ? multiplier : 1f;
        }

        /// <summary>
        /// 设置当前攻击段伤害（PlayerAttack 按连段调用，-1 恢复用 baseDamage）。
        /// </summary>
        public void SetCurrentAttackDamage(float damage)
        {
            currentAttackDamage = damage;
        }

        /// <summary>
        /// 设置当前攻击的冲击力（普攻每刀 0、突刺/大招施放侧调用；每刀覆盖写天然防残留）。
        /// </summary>
        public void SetCurrentAttackImpact(float impact)
        {
            currentAttackImpact = impact;
        }

        /// <summary>
        /// 读取当前攻击的冲击力（CombatHandler 命中结算时调用，与 BOSS 强韧度比较决定打断）。
        /// </summary>
        public float GetAttackImpact()
        {
            return currentAttackImpact;
        }

        /// <summary>
        /// 设置基础伤害（可由装备系统调用）
        /// </summary>
        public void SetBaseDamage(int damage)
        {
            baseDamage = damage;
        }

        /// <summary>
        /// 添加伤害加成（可由buff系统调用）
        /// </summary>
        public void AddDamageBonus(int bonus)
        {
            damageBonus += bonus;
        }

        /// <summary>
        /// 清除伤害加成
        /// </summary>
        public void ClearDamageBonus()
        {
            damageBonus = 0;
        }

        private void Awake()
        {
            // 如果owner未设置，自动设为根物体
            if (owner == null)
            {
                owner = transform.root.gameObject;
            }

            // 获取组件引用（所有组件都在同一物体上，使用GetComponent）
            health = GetComponent<Health>();
            mana = GetComponent<Mana>();
            stamina = GetComponent<Stamina>();

            // Health是必须的
            if (health == null)
            {
                Debug.LogError("[BattleAttributes] 未找到Health组件！", this);
            }
            else
            {
                Debug.Log($"[BattleAttributes] 成功获取Health组件", this);
            }

            // Mana是可选的
            if (mana == null)
            {
                Debug.Log($"[BattleAttributes] 未找到Mana组件（该角色无法力值）", this);
            }
            else
            {
                Debug.Log($"[BattleAttributes] 成功获取Mana组件", this);
            }

            // Stamina是可选的
            if (stamina == null)
            {
                Debug.Log($"[BattleAttributes] 未找到Stamina组件（该角色无体力值）", this);
            }
            else
            {
                Debug.Log($"[BattleAttributes] 成功获取Stamina组件", this);
            }

            // BattleWill是可选的（玩家战意）
            battleWill = GetComponent<BattleWill>();

            // Poise是可选的（失衡值，BOSS 侧）
            poise = GetComponent<Poise>();
        }
    }
}
