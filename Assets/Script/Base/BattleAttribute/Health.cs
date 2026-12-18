using Script.Base.Interface.Battle;
using UnityEngine;
using UnityEngine.Events;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 敌人血量管理脚本，实现IDamageable接口
    /// </summary>
    public class Health : MonoBehaviour, IDamageable
    {
        [Header("血量配置")]
        [Tooltip("最大血量")]
        public int maxHealth = 100;

        [Header("死亡动画配置")]
        [Tooltip("死亡动画Trigger名称（固定为\"Die\"）")]
        public string deathTriggerName = "Die";

        // 当前血量
        private int currentHealth;

        // Awake 时读到的序列化上限（仅用于 Start 对齐时输出诊断日志）
        private int initializedMaxHealth;

        // Animator组件引用
        private Animator animator;

        // 是否已死亡
        private bool isDead = false;

        // 是否已经受过伤（Start 的开局满血兜底只在「从未受伤」时执行）
        private bool hasTakenDamage = false;

        // 血量变化事件
        private UnityEvent<int> onHealthChanged = new UnityEvent<int>();

        /// <summary>
        /// 血量变化事件（实现IDamageable接口）
        /// </summary>
        public UnityEvent<int> OnHealthChanged => onHealthChanged;

        /// <summary>
        /// 受击反应事件（参数 = 本次伤害值，恒为正）：扣血后触发，语义 = 驱动受击动画/受击硬直。
        /// 所有走 <see cref="TakeDamage"/> 的伤害都会触发；格挡/招架在更前置的裁决里返回，不扣血也不发本事件。
        /// </summary>
        public UnityEvent<int> OnHurtReaction = new UnityEvent<int>();

        /// <summary>
        /// 穿甲伤害事件（参数 = 本次伤害值，恒为正）：只有 <see cref="TakeChipDamage"/> 会触发。
        /// 语义 = 「格挡成功也挡不住的那一部分伤害」——只驱动受伤红晕/血条，不驱动受击动画与硬直。
        /// </summary>
        public UnityEvent<int> OnChipDamage = new UnityEvent<int>();

        private void Awake()
        {
            // 初始化血量为最大值（此时读到的是场景/预制体上序列化的 maxHealth）
            currentHealth = maxHealth;
            initializedMaxHealth = maxHealth;

            // 获取Animator组件
            animator = GetComponentInParent<Animator>();
            if (animator == null)
            {
                Debug.LogWarning("[Health] 未找到Animator组件，死亡动画可能无法播放", this);
            }
        }

        /// <summary>
        /// 开局满血兜底（修复「血条开局没有充满」）：
        /// 配表应用器（PlayerConfigApplier / BossConfigApplier）是在 Awake 阶段用 xlsx 值覆盖 maxHealth 的，
        /// 而本组件已在 Awake 里按【场景序列化值】初始化过 currentHealth —— 两者一撞，开局就是
        /// 「当前血量 = 旧序列化上限、上限 = 表值」（玩家实测 100/250 ⇒ 血条只显示 40%）。
        /// Awake 全部跑完之后在 Start 再同步一次：只要还没受过伤，就把当前血量对齐到上限（= 满血）。
        /// 同时覆盖「上限被调小」的情况（currentHealth 会被夹到新上限）。
        /// </summary>
        private void Start()
        {
            if (isDead || hasTakenDamage) return;
            if (currentHealth == maxHealth) return;

            int prev = currentHealth;
            currentHealth = maxHealth;                 // 属性上限即开局血量 ⇒ 血条必然满
            onHealthChanged.Invoke(0);                 // 变化量 0：通知 UI 读当前值刷新（血条/虚条一起对齐）
            Debug.Log($"[Health] {gameObject.name} 开局血量对齐上限：{prev} → {currentHealth}/{maxHealth}" +
                      $"（Awake 时的序列化上限为 {initializedMaxHealth}，已被配表覆盖）", this);
            HealthProbe("Start 开局对齐 cur=" + currentHealth + " max=" + maxHealth + " prevSerializedMax=" + initializedMaxHealth);
        }

        /// <summary>
        /// 受到伤害（实现IDamageable接口）
        /// </summary>
        /// <param name="damage">伤害值</param>
        /// <returns>是否成功受到伤害</returns>
        [Tooltip("失衡易伤倍率：BOSS 失衡中受伤 ×此值（BossConfig BossBase 的 imbalanceVulnMultiplier）")]
        public float imbalanceVulnMultiplier = 1.5f;

        public bool TakeDamage(int damage)
        {
            HealthProbe("TakeDamage 进入 damage=" + damage + " cur=" + currentHealth + " isDead=" + isDead);
            // 如果已经死亡，不再受到伤害
            if (isDead)
            {
                return false;
            }

            // 无敌判定：扣血前询问父链上所有 IDamageImmune（受击 i-frame / 演出无敌），
            // 任一免疫则整次伤害忽略 —— 不扣血、不发 OnHealthChanged、不发 OnHurtReaction。
            // 放在防御判定之前：无敌是状态性的，不该再走格挡/招架的结算与表现。
            if (IsImmuneToDamage(damage))
            {
                return false;
            }

            // 防御判定：扣血前询问父链上所有 IDamageDefender，
            // 任一声明防住则本次伤害完全免伤（不扣血、不触发 onHealthChanged）
            var defenders = GetComponentsInParent<IDamageDefender>(false);
            foreach (var defender in defenders)
            {
                if (defender != null && defender.TryDefend(damage, null))
                {
                    return false;
                }
            }

            // 确保伤害值为正数
            if (damage <= 0)
            {
                return false;
            }

            // 失衡易伤：同物体 Poise 处于失衡中时，受到伤害按 imbalanceVulnMultiplier 放大
            // （失衡=伤害爆发窗口，BossConfig BossBase 的 imbalanceVulnMultiplier）
            var poise = GetComponent<Script.Base.BattleAttribute.Poise>();
            if (poise != null && poise.IsImbalanced)
            {
                damage = Mathf.RoundToInt(damage * imbalanceVulnMultiplier);
            }

            return ApplyRawDamage(damage);
        }

        /// <summary>
        /// 穿甲伤害（2026-10-25 用户定案：BOSS 刀气是穿甲攻击）：格挡成功后仍要扣掉的那一部分血。
        /// 与 <see cref="TakeDamage"/> 的差别：
        ///   ① 不询问 IDamageDefender（格挡/招架都挡不住这一份）；
        ///   ② 不发 OnHurtReaction（不播受击动画、不进受击硬直、不上受击无敌帧）；
        ///   ③ 只发 OnHealthChanged（血条）与 OnChipDamage（受伤红晕）；致死照常走 Die()。
        /// 无敌帧/演出无敌仍生效（<see cref="IsImmuneToDamage"/>）。
        /// </summary>
        public bool TakeChipDamage(int damage)
        {
            HealthProbe("TakeChipDamage 进入 damage=" + damage + " cur=" + currentHealth + " isDead=" + isDead);
            if (isDead || damage <= 0) return false;
            if (IsImmuneToDamage(damage))
            {
                HealthProbe("穿甲伤害被无敌帧忽略 damage=" + damage);
                return false;
            }
            return ApplyRawDamage(damage, false);
        }

        /// <summary>
        /// 无敌判定：询问父链上的所有 <see cref="IDamageImmune"/>，任一返回 true 即本次伤害整次忽略。
        /// </summary>
        private bool IsImmuneToDamage(int damage)
        {
            var immunes = GetComponentsInParent<IDamageImmune>(false);
            foreach (var immune in immunes)
            {
                if (immune != null && immune.IsDamageImmune(damage))
                {
                    HealthProbe("伤害被无敌帧忽略 damage=" + damage);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// 实际扣血（<see cref="TakeDamage"/> 的公共尾部）：扣血 → OnHealthChanged → OnHurtReaction/OnChipDamage → Die。
        /// </summary>
        /// <param name="fireHurtReaction">true=发 OnHurtReaction（普通受击）；false=发 OnChipDamage（穿甲伤害，不播受击）</param>
        private bool ApplyRawDamage(int damage, bool fireHurtReaction = true)
        {
            // 如果已经死亡，不再受到伤害（直连入口自带守卫）
            if (isDead)
            {
                return false;
            }

            // 确保伤害值为正数
            if (damage <= 0)
            {
                return false;
            }

            hasTakenDamage = true;

            // 记录受伤前的血量
            int previousHealth = currentHealth;

            // 减少血量
            currentHealth -= damage;

            // 确保血量不低于0
            if (currentHealth < 0)
            {
                currentHealth = 0;
            }

            // 计算实际血量变化量（负数表示减少）
            int healthChange = currentHealth - previousHealth;

            // 触发血量变化事件
            onHealthChanged.Invoke(healthChange);
            HealthProbe("ApplyRawDamage 扣血完成 prev=" + previousHealth + " cur=" + currentHealth + " change=" + healthChange);

            Debug.Log($"[Health] {gameObject.name} 受到 {damage} 点伤害，剩余血量: {currentHealth}/{maxHealth}", this);

            // 受击反应（受击动画/硬直）：扣血且未死亡时发。
            // 放在 OnHealthChanged 之后、Die() 之前 —— UI 先对齐，受击反馈再触发。
            // 穿甲伤害（fireHurtReaction=false）改发 OnChipDamage：只驱动红晕，不播受击。
            if (currentHealth > 0)
            {
                if (fireHurtReaction) OnHurtReaction.Invoke(damage);
                else OnChipDamage.Invoke(damage);
            }

            // 检查是否死亡
            if (currentHealth <= 0 && !isDead)
            {
                Die();
            }

            return true;
        }

        /// <summary>
        /// 获取当前血量（实现IDamageable接口）
        /// </summary>
        /// <returns>当前血量值</returns>
        public int GetCurrentHealth()
        {
            return currentHealth;
        }

        /// <summary>
        /// 恢复血量并复活（showcase 展示/测试用）：设满血、清除死亡状态、触发事件。
        /// </summary>
        public void RestoreHealth(int amount = -1)
        {
            if (amount < 0) amount = maxHealth;
            currentHealth = Mathf.Min(amount, maxHealth);
            isDead = false;
            onHealthChanged.Invoke(0); // 通知 UI 刷新（变化量 0，UI 读当前值）
            HealthProbe("RestoreHealth 恢复至 cur=" + currentHealth + " max=" + maxHealth + " isDead=" + isDead);
        }

        /// <summary>
        /// 是否已死亡（实现IDamageable接口）
        /// </summary>
        /// <returns>是否死亡</returns>
        public bool IsDead()
        {
            return isDead;
        }

        /// <summary>
        /// 死亡处理
        /// </summary>
        private void Die()
        {
            isDead = true;

            Debug.Log($"[Health] {gameObject.name} 已死亡", this);

            // 播放死亡动画
            if (animator != null)
            {
                animator.SetTrigger(deathTriggerName);
                Debug.Log($"[Health] 播放死亡动画Trigger: {deathTriggerName}", this);
            }

            // 禁用移动/AI脚本
            DisableMovementAndAI();

            // 禁用碰撞体
            DisableColliders();

            // 注意：不销毁尸体，保持场景中的存在
        }

        /// <summary>
        /// 禁用移动和AI相关脚本
        /// </summary>
        private void DisableMovementAndAI()
        {
            // 获取所有MonoBehaviour组件
            MonoBehaviour[] behaviours = GetComponents<MonoBehaviour>();

            foreach (MonoBehaviour behaviour in behaviours)
            {
                // 跳过自身脚本
                if (behaviour == this) continue;

                // 根据组件类型判断是否为移动或AI脚本
                string typeName = behaviour.GetType().Name.ToLower();
                
                // 常见的移动/AI脚本关键词
                if (typeName.Contains("move") || 
                    typeName.Contains("ai") || 
                    typeName.Contains("controller") || 
                    typeName.Contains("agent") ||
                    typeName.Contains("nav"))
                {
                    behaviour.enabled = false;
                    Debug.Log($"[Health] 禁用脚本: {behaviour.GetType().Name}", this);
                }
            }
        }

        /// <summary>
        /// 禁用所有碰撞体
        /// </summary>
        private void DisableColliders()
        {
            Collider[] colliders = GetComponentsInChildren<Collider>(true);

            foreach (Collider collider in colliders)
            {
                collider.enabled = false;
            }

            Debug.Log($"[Health] 已禁用 {colliders.Length} 个碰撞体", this);
        }

#if UNITY_EDITOR
        /// <summary>
        /// 编辑器下重置组件时设置默认值
        /// </summary>
        private void Reset()
        {
            maxHealth = 100;
            deathTriggerName = "Die";
        }
#endif

        /// <summary>
        /// 伤害链路探针（临时）：写项目根 ProbeLogs/damage_chain_log.txt（避免 Temp 被清）。
        /// </summary>
        private void HealthProbe(string msg)
        {
            try
            {
                string root = System.IO.Directory.GetParent(Application.dataPath).FullName;
                string dir = System.IO.Path.Combine(root, "ProbeLogs");
                System.IO.Directory.CreateDirectory(dir);
                string path = System.IO.Path.Combine(dir, "damage_chain_log.txt");
                System.IO.File.AppendAllText(path, "t=" + Time.time.ToString("0.000") + " [Health:"
                + transform.root.name + "] " + msg + System.Environment.NewLine);
            }
            catch (System.Exception) { }
        }
    }
}
