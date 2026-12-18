using Script.Base.Interface.Battle;

/// <summary>
/// 调试作弊：玩家无敌（「调试选项 → 玩家无限血量」）。
///
/// 为什么做成 <see cref="IDamageImmune"/> 组件而不是改 Health：
///   Health 在扣血前会遍历父链上的 IDamageImmune，任一返回 true 就整次忽略
///   （不扣血、不发 OnHealthChanged、不发 OnHitReaction）——正好等于"无限血量"，
///   而且完全不碰核心结算代码，关掉调试选项时行为与原本逐字节一致。
///
/// 挂载：运行时由 GameFlowController.ApplyDebugOptions() 加到**玩家根物体**上
/// （Health 挂在 BattleAttributes 子物体，根物体在其父链内，能被 GetComponentsInParent 找到）。
/// 是否免疫直接读静态开关 ⇒ 中途取消勾选也能立刻失效。
/// </summary>
public class DebugDamageImmune : UnityEngine.MonoBehaviour, IDamageImmune
{
    public bool IsDamageImmune(int damage)
    {
        return GameFlowDebugOptions.PlayerInvincible;
    }
}
