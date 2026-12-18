using Script.Base.Hitbox;
using UnityEngine;

namespace Script.Player
{
    /// <summary>
    /// Katana 动画事件包装器
    /// 挂载位置：Player（有 Animator 的物体）
    /// 作用：将 Animator 的 Animation Event 转发到武器上的 HitboxController
    /// </summary>
    public class KatanaAnimationEvents : MonoBehaviour
    {
        [Header("引用设置")]
        [Tooltip("武器下的 HitboxController 组件")]
        public HitboxController hitboxController;

        private PlayerSkill playerSkill; // 突刺的 EnableHitbox 事件走简化分支

        private void Start()
        {
            playerSkill = GetComponent<PlayerSkill>();
        }

        /// <summary>
        /// 启用 Hitbox（由 Animation Event 调用）
        /// </summary>
        public void EnableHitbox()
        {
            if (hitboxController != null)
            {
                hitboxController.EnableHitbox();
            }
            else
            {
                Debug.LogWarning("KatanaAnimationEvents: HitboxController 未指定！");
            }

            // 突刺（SPAttack02 的 EnableHitbox 事件）只开关碰撞箱：
            // 伤害/削韧在施放时已定（skillDamage 绝对值），不消耗普攻体力、不设段位伤害、不播连段刀光
            // 突刺音已在 PlayerSkill.TrySkill 按下瞬间播放（用户 2026-10-21 口径），这里不再出声。
            if (playerSkill != null && playerSkill.IsSkillActive)
            {
                return;
            }

            // 每次挥刀（开 hitbox）通知 PlayerAttack：扣体力（按段每次挥刀消耗）+ 设伤害
            // A3 有两次挥刀 → 每次独立扣/设
            var playerAttack = GetComponent<PlayerAttack>();
            if (playerAttack != null)
            {
                playerAttack.OnAttackSwing();
            }
        }

        /// <summary>
        /// 禁用 Hitbox（由 Animation Event 调用）
        /// </summary>
        public void DisableHitbox()
        {
            if (hitboxController != null)
            {
                hitboxController.DisableHitbox();
            }
            else
            {
                Debug.LogWarning("KatanaAnimationEvents: HitboxController 未指定！");
            }
        }
    }
}
