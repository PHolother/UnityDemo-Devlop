using System;
using UnityEngine;
using Script.Base.BattleAttribute;

/// <summary>
/// 100% 战意「白色残影」—— 取代原本挂在身体中间的蓄力光效（PlayerBattleWillVFX 的 Light 档已关）。
///
/// 口径（2026-10-18 用户定案）：
///   · 战意 ≥100% 且 &lt;200% 时，玩家**每个动作**都留残影——走路、攻击、技能、闪避、格挡都算；
///   · 残影频率 0.25s / 张（可调），颜色**白色**（与大招的蓝色滞留残影区分开）；
///   · 残影**复用大招的 PlayerGhostTrail**（BakeMesh 剪影），只走「生成后立即渐隐销毁」这条路径，
///     不占用大招的滞留残影列表，因此两套可以同时存在而互不干扰；
///   · 战意抵达 200% 后残影**消失**（该档由冰霜附魔 + 大招表现接手）。
///
/// 实现要点：只在「动作中」按固定节拍采样（不每帧采样，省 BakeMesh 开销）；动作刚开始先立刻留一张，
/// 让「按下移动/攻击的瞬间」就有影。卡肉时 Time.deltaTime = 0 ⇒ 自然不重复采样。
/// 安全：任何异常只 Debug.LogWarning，绝不影响战斗。
/// </summary>
public class PlayerWillGhostTrail : MonoBehaviour
{
    [Header("触发线（战意窗口）")]
    [Tooltip("下触发线：战意 ≥ 此值开始留白影（默认 100）")]
    [SerializeField] private float willThreshold100 = 100f;
    [Tooltip("上触发线：战意 ≥ 此值白影消失（默认 200；200% 档由冰霜附魔/大招接手）")]
    [SerializeField] private float willThreshold200 = 200f;

    [Header("残影节奏与外观")]
    [Tooltip("残影间隔（秒/张）：0.15 = 每秒约 6.7 张，走路与攻击共用同一节拍（2026-10-18 用户定案）")]
    [SerializeField] private float ghostInterval = 0.15f;
    [Tooltip("残影颜色：白色半透明（大招残影是蓝色 heldColor，两者区分）")]
    [SerializeField] private Color ghostColor = new Color(1f, 1f, 1f, 0.42f);
    [Tooltip("残影渐隐时长（秒）：取略大于「间隔 × 同屏张数」（0.15 × 3 = 0.45 → 用 0.5），由同屏上限环形淘汰最旧的一张 ⇒ 任一时刻画面恒定 3 张")]
    [SerializeField] private float ghostLifetime = 0.5f;

    [Tooltip("同屏最多保留几张残影（环形淘汰：超过就把最旧的一张立即销毁）。3 = 任何时刻最多 3 张")]
    [SerializeField] private int maxConcurrentGhosts = 3;

    [Header("哪些动作留影")]
    [Tooltip("走路（有移动输入/实际速度超过阈值）留影")]
    [SerializeField] private bool onMove = true;
    [Tooltip("普攻 / 连段攻击留影")]
    [SerializeField] private bool onAttack = true;
    [Tooltip("突刺（E 技能）留影")]
    [SerializeField] private bool onSkill = true;
    [Tooltip("闪避翻滚留影")]
    [SerializeField] private bool onDodge = true;
    [Tooltip("格挡/招架留影")]
    [SerializeField] private bool onGuard = true;
    [Tooltip("站桩（无任何动作）时也留影：默认关——只保留「动作」残影")]
    [SerializeField] private bool onIdle = false;
    [Tooltip("移动速度低于此值视为站桩（米/秒）")]
    [SerializeField] private float moveSpeedThreshold = 0.2f;

    // ---------------------------------------------------------------- 引用
    private BattleWill will;
    private PlayerMove move;
    private PlayerAttack attack;
    private PlayerSkill skill;
    private PlayerGuardController guard;
    private PlayerUltimateSkill ultimate;
    private PlayerGhostTrail ghostTrail;

    private float timer;
    private bool wasActing;
    private bool warned;
    private bool resolved;

    private void Awake()
    {
        Resolve();
    }

    private void Resolve()
    {
        if (resolved && will != null && ghostTrail != null) return;
        try
        {
            if (will == null) will = GetComponentInChildren<BattleWill>(true);
            if (will == null) will = GetComponentInParent<BattleWill>(true);
            if (move == null) move = GetComponent<PlayerMove>();
            if (attack == null) attack = GetComponent<PlayerAttack>();
            if (skill == null) skill = GetComponent<PlayerSkill>();
            if (guard == null) guard = GetComponent<PlayerGuardController>();
            if (ultimate == null) ultimate = GetComponent<PlayerUltimateSkill>();

            // 复用大招的残影组件：没有就补一个（场景里已挂在 Player 上，这里是兜底）
            if (ghostTrail == null) ghostTrail = GetComponent<PlayerGhostTrail>();
            if (ghostTrail == null) ghostTrail = gameObject.AddComponent<PlayerGhostTrail>();

            resolved = will != null && ghostTrail != null;
        }
        catch (Exception e)
        {
            Warn("引用解析失败：" + e.Message);
        }
    }

    private void Update()
    {
        try
        {
            if (!resolved) Resolve();
            if (will == null || ghostTrail == null) return;

            float w = will.GetCurrentWill();
            bool inWindow = w >= willThreshold100 - 0.01f && w < willThreshold200;

            // 大招演出期间不采样：战意已清零（不满足窗口），这里再加一道保险
            if (!inWindow || (ultimate != null && ultimate.IsUltimateActive))
            {
                timer = 0f;
                wasActing = false;
                return;
            }

            bool acting = IsActing();
            if (!acting)
            {
                timer = 0f;
                wasActing = false;
                return;
            }

            if (!wasActing) timer = Mathf.Max(0f, ghostInterval); // 动作开始：立刻留第一张
            wasActing = true;

            timer += Time.deltaTime;
            if (timer >= ghostInterval)
            {
                timer = 0f;
                Capture();
            }
        }
        catch (Exception e)
        {
            Warn("残影采样失败（已忽略）：" + e.Message);
        }
    }

    /// <summary>当前是否处于「会留影」的动作中。</summary>
    private bool IsActing()
    {
        if (onMove)
        {
            float speed = move != null ? move.GetCurrentSpeed() : 0f;
            if (speed >= moveSpeedThreshold) return true;
            if (move != null && move.IfMove()) return true;
        }
        if (onAttack && attack != null && attack.IsAttacking) return true;
        if (onSkill && skill != null && skill.IsSkillActive) return true;
        if (onDodge && move != null && move.IsDodging) return true;
        if (onGuard && guard != null && guard.IsGuardActive) return true;
        return onIdle;
    }

    private void Capture()
    {
        if (ghostTrail == null) return;
        ghostTrail.CaptureFadingGhost(ghostColor, ghostLifetime, maxConcurrentGhosts);
    }

    private void Warn(string msg)
    {
        if (warned) return;
        warned = true;
        Debug.LogWarning("[PlayerWillGhostTrail] " + msg, this);
    }
}
