using UnityEngine;
using UnityEngine.Events;

namespace Script.Base.BattleAttribute
{
    /// <summary>
    /// 体力值管理组件（耐力/精力）。
    /// 规则：
    /// - 最大体力 maxStamina（默认 100，可由 PlayerConfig.xlsx 配置）
    /// - 消耗是瞬间的（ConsumeStamina 立即扣减并触发事件）
    /// - 停止消耗 staminaRegenDelay 秒后才开始恢复
    /// - 恢复按每秒 staminaRegenRate 平滑增长（每帧按 deltaTime 累加，非一次性跳变）
    /// - 消耗/恢复都触发 OnStaminaChanged（传变化量，负=消耗/正=恢复）
    /// </summary>
    public class Stamina : MonoBehaviour
    {
        [Header("体力值配置")]
        [Tooltip("最大体力值")]
        public float maxStamina = 100f;

        [Header("恢复配置")]
        [Tooltip("体力每秒恢复量")]
        public float staminaRegenRate = 20f;
        [Tooltip("停止消耗后延迟开始恢复（秒）")]
        public float staminaRegenDelay = 1f;

        [Header("调试")]
        [Tooltip("调试：无限体力（开始界面「调试选项」运行时开启）。开启后消耗不扣减、始终视为充足。" +
                 "未开启时行为与原来逐字节一致")]
        public bool debugInfiniteStamina;

        [Header("恢复倍率（外部系统临时压低）")]
        [Tooltip("当前恢复速度倍率（1=正常；防御系统如 PlayerGuardController 在格挡期间设置）")]
        [SerializeField] private float regenMultiplier = 1f;

        // 当前体力（float，支持平滑恢复的亚单位精度）
        private float currentStamina;
        // 最近一次消耗的时间：恢复只在"停耗 staminaRegenDelay 秒后"开始
        private float lastConsumeTime = -999f;

        // 体力变化事件（传递变化量，负数=消耗，正数=恢复）
        private UnityEvent<float> onStaminaChanged = new UnityEvent<float>();

        public UnityEvent<float> OnStaminaChanged => onStaminaChanged;

        private void Awake()
        {
            currentStamina = maxStamina;
        }

        private void Update()
        {
            // 体力恢复：停耗 staminaRegenDelay 秒后，按每秒 staminaRegenRate 平滑增长
            if (currentStamina >= maxStamina) return;
            if (Time.time - lastConsumeTime < staminaRegenDelay) return;

            float prev = currentStamina;
            currentStamina = Mathf.Min(maxStamina, currentStamina + staminaRegenRate * regenMultiplier * Time.deltaTime);
            float change = currentStamina - prev;
            if (change > 0.001f)
            {
                onStaminaChanged.Invoke(change);
            }
        }

        /// <summary>
        /// 消耗体力（瞬间）。体力不足时返回 false（调用方可不执行动作）。
        /// </summary>
        /// <param name="amount">消耗量</param>
        /// <returns>是否成功消耗</returns>
        public bool ConsumeStamina(float amount)
        {
            if (amount <= 0f) return false;
            if (debugInfiniteStamina)
            {
                currentStamina = maxStamina;   // 调试：永远满，调用方拿到"消耗成功"
                return true;
            }
            if (currentStamina < amount) return false; // 体力不足

            float prev = currentStamina;
            currentStamina -= amount;
            if (currentStamina < 0f) currentStamina = 0f;

            // 记录消耗时刻：之后 staminaRegenDelay 秒内不恢复
            lastConsumeTime = Time.time;

            float change = currentStamina - prev;
            onStaminaChanged.Invoke(change);

            Debug.Log($"[Stamina] {gameObject.name} 消耗 {amount:0.#} 点体力，剩余: {currentStamina:0.#}/{maxStamina:0.#}", this);
            return true;
        }

        /// <summary>
        /// 平滑消耗（每帧小量扣减，供疾跑等持续消耗使用）：静默（不打印日志，避免每帧刷屏）。
        /// </summary>
        /// <param name="amount">本帧消耗量（通常 = 每秒消耗 × Time.deltaTime）</param>
        /// <returns>扣减后是否仍有体力（false = 已耗尽，调用方应停止该持续消耗）</returns>
        public bool DrainStamina(float amount)
        {
            if (amount <= 0f) return false;
            if (debugInfiniteStamina)
            {
                currentStamina = maxStamina;   // 调试：持续消耗也不掉
                return true;
            }
            if (currentStamina <= 0f) return false;

            float prev = currentStamina;
            currentStamina = Mathf.Max(0f, currentStamina - amount);
            lastConsumeTime = Time.time;   // 持续消耗期间不触发恢复

            float change = currentStamina - prev;
            if (change < -0.0001f) onStaminaChanged.Invoke(change);
            return currentStamina > 0f;
        }

        /// <summary>
        /// 直接恢复体力（外部接口，如道具/特殊效果）。
        /// </summary>
        public void RestoreStamina(float amount)
        {
            if (amount <= 0f) return;
            float prev = currentStamina;
            currentStamina = Mathf.Min(maxStamina, currentStamina + amount);
            float change = currentStamina - prev;
            if (change > 0.001f)
            {
                onStaminaChanged.Invoke(change);
            }
        }

        /// <summary>
        /// 调试选项「玩家无限体力」入口：开=消耗不扣减且立即回满；关=恢复正常体力规则。
        /// </summary>
        public void SetDebugInfiniteStamina(bool on)
        {
            debugInfiniteStamina = on;
            if (on)
            {
                currentStamina = maxStamina;
                lastConsumeTime = -999f;
                onStaminaChanged.Invoke(0f);   // 变化量 0：通知 UI 读当前值刷新
            }
        }

        /// <summary>
        /// 设置恢复速度倍率（外部防御系统用：格挡期间压低恢复）。1=正常，0.2=原速 20%。
        /// </summary>
        public void SetRegenMultiplier(float multiplier)
        {
            regenMultiplier = Mathf.Max(0f, multiplier);
        }

        /// <summary>
        /// 获取当前体力（float，UI 可直接用）。
        /// </summary>
        public float GetCurrentStamina() => currentStamina;

        /// <summary>
        /// 是否体力耗尽。
        /// </summary>
        public bool IsExhausted => currentStamina <= 0f;

#if UNITY_EDITOR
        private void Reset()
        {
            maxStamina = 100f;
            staminaRegenRate = 20f;
            staminaRegenDelay = 1f;
        }
#endif
    }
}
