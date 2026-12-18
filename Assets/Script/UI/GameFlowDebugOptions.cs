/// <summary>
/// 开始界面「调试选项」的开关状态 —— **只存在于内存，不落盘**。
///
/// 用户口径（2026-10-23）：
///   · 进入游戏时，勾选的选项生效，未勾选的**不生效**（不回退成"上次的勾选"）；
///   · 四个开关互不干扰，可任意组合共存；
///   · **每次打开游戏都重置**（不持久化、不写 PlayerPrefs / 不写文件）。
///
/// 实现要点：
///   · 静态字段天然是「每次启动进程 = 全 false」；
///   · 但编辑器关闭 domain reload 时静态会跨 Play 会话残留 ⇒ <see cref="GameFlowController"/> 的
///     Initialize 里显式调用 <see cref="ResetAll"/>，保证"每次打开游戏不保留"。
///   · 场景重载（「开始战斗」/「再打一次」）**不会**清空本状态：勾选要跨重载带进战斗。
/// </summary>
public static class GameFlowDebugOptions
{
    /// <summary>BOSS 无 AI：关掉 BossAIController（不决策、不移动、不出招，动画与表现照常）。</summary>
    public static bool BossNoAI;

    /// <summary>玩家无限血量：给玩家挂 <see cref="DebugDamageImmune"/>，Health 扣血前免疫一切伤害。</summary>
    public static bool PlayerInvincible;

    /// <summary>玩家无限体力：体力消耗不扣减（Stamina.debugInfiniteStamina）。</summary>
    public static bool PlayerInfiniteStamina;

    /// <summary>玩家常驻满战意：战意固定 200%、不衰退、消耗后当帧回满（BattleWill 的固定档位通道）。</summary>
    public static bool PlayerAlwaysFullWill;

    /// <summary>是否有任意开关被勾选（日志/调试用）。</summary>
    public static bool Any
    {
        get { return BossNoAI || PlayerInvincible || PlayerInfiniteStamina || PlayerAlwaysFullWill; }
    }

    /// <summary>全部关闭（每次启动游戏 / 进入战斗前重新读取时用）。</summary>
    public static void ResetAll()
    {
        BossNoAI = false;
        PlayerInvincible = false;
        PlayerInfiniteStamina = false;
        PlayerAlwaysFullWill = false;
    }

    /// <summary>一行摘要（打日志用）。</summary>
    public static string Describe()
    {
        return "BOSS无AI=" + BossNoAI
             + " 无限血量=" + PlayerInvincible
             + " 无限体力=" + PlayerInfiniteStamina
             + " 常驻满战意=" + PlayerAlwaysFullWill;
    }
}
