using System.Collections;
using UnityEngine;
using UnityEngine.UI;
using Script.Base.BattleAttribute;

/// <summary>
/// BOSS血条管理器
/// 负责控制BOSS血条的显示/隐藏和更新
/// </summary>
public class BossHealthBarManager : MonoBehaviour
{
    [Header("UI引用")]
    [Tooltip("BOSS血条Slider")]
    [SerializeField] private Slider bossHealthSlider;

    [Tooltip("BOSS血条容器（用于整体显示/隐藏）")]
    [SerializeField] private GameObject bossHealthBarContainer;

    [Header("BOSS组件引用")]
    [Tooltip("BOSS的Health组件（在BattleAttributes子物体上）")]
    [SerializeField] private Health bossHealth;

    [Tooltip("BOSS的NoticePlayer组件（用于检测战斗开始）")]
    [SerializeField] private NoticePlayer noticePlayer;

    [Header("虚条（延迟衰减）配置——同玩家 PlayerUIManager 逻辑")]
    [Tooltip("虚条开始消退前的延迟（秒）：此时间内不再被扣才消退")]
    public float ghostFadeDelay = 0.5f;
    [Tooltip("虚条每秒消退量")]
    public float ghostFadeRate = 80f;

    // 虚血条组件（运行时 AddComponent 到血条 Slider 上，Awake 时创建 Ghost Fill 子物体）
    private DelayedBar healthGhost;

    // 内部状态
    private bool isBattleStarted = false;
    private bool isBossDead = false;

    private void Start()
    {
        // 初始隐藏BOSS血条容器
        if (bossHealthBarContainer != null)
        {
            bossHealthBarContainer.SetActive(false);
        }

        // 验证bossHealth
        if (bossHealth == null)
        {
            Debug.LogError("[BossHealthBarManager] 未设置BOSS的Health组件！");
            return;
        }

        // 验证noticePlayer
        if (noticePlayer == null)
        {
            Debug.LogError("[BossHealthBarManager] 未设置BOSS的NoticePlayer组件！");
            return;
        }

        // 订阅事件
        noticePlayer.OnBattleStart.AddListener(OnBattleStart);
        bossHealth.OnHealthChanged.AddListener(OnBossHealthChanged);

        // 虚血条（延迟衰减）：同玩家血条逻辑——DelayedBar 在 Awake 时创建 Ghost Fill 子物体
        // （插在 Background 与 Fill Area 之间，渲染在原条下方）。血条容器战斗开始前隐藏，
        // Awake 延迟到激活时执行；颜色粉红半透明（同玩家血条虚条，用户定案回退）。
        if (bossHealthSlider != null)
        {
            healthGhost = bossHealthSlider.gameObject.AddComponent<DelayedBar>();
            healthGhost.ApplyGhostColor(new Color(1f, 0.6f, 0.6f, 0.5f));
            healthGhost.Configure(ghostFadeDelay, ghostFadeRate);
        }

        // 失衡条（满=稳定的剩余稳定度条，血条下方）：Update 每帧轮询 BOSS Poise 驱动显示
        bossPoise = bossHealth != null ? bossHealth.GetComponent<Script.Base.BattleAttribute.Poise>() : null;
        if (bossPoise != null && poiseFill != null)
        {
            // 失衡条初始隐藏，战斗开始与血条一同显示（OnBattleStart）
            if (poiseFill.transform.parent.gameObject != bossHealthBarContainer)
            {
                poiseFill.transform.parent.gameObject.SetActive(false);
            }
            // 兜底：fillAmount 只对 Filled 类型 Image 生效（曾因 Simple 类型整条不动，只有颜色变化）。
            // 固定水平左起填充：常态满条，削韧从右往左扣，失衡期从左往右充回。
            if (poiseFill.type != Image.Type.Filled || poiseFill.fillMethod != Image.FillMethod.Horizontal)
            {
                poiseFill.type = Image.Type.Filled;
                poiseFill.fillMethod = Image.FillMethod.Horizontal;
                poiseFill.fillOrigin = (int)Image.OriginHorizontal.Left;
                Debug.Log("[BossHealthBarManager] PoiseBarFill 非 Filled/Horizontal，已代码兜底修正");
            }
            // 兜底 2：Filled 的裁剪渲染必须有 sprite——sprite 为 null 时 Image 退化为整块四边形，
            // fillAmount 写多少画面都不变（黄条不缩减的最终根因，Play 截图对比实证）。
            // 缺 sprite 时创建 1x1 白图，保证扣条/充条可见。
            if (poiseFill.sprite == null)
            {
                var whiteTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                whiteTex.SetPixel(0, 0, Color.white);
                whiteTex.Apply();
                poiseFill.sprite = Sprite.Create(whiteTex, new Rect(0f, 0f, 1f, 1f), new Vector2(0.5f, 0.5f), 1f);
                Debug.Log("[BossHealthBarManager] PoiseBarFill 缺 sprite，已创建 1x1 白图（Filled 裁剪渲染需要）");
            }
            poiseBaseColor = poiseFill.color;   // 记住场景配置的常态色（黄），失衡闪烁结束后恢复
            poiseFill.fillAmount = 1f;          // 初始满条（稳定态）
            bossPoise.OnImbalance.AddListener(StartPoiseShake);   // 失衡冲击：失衡条旋转抖动
        }
        else
        {
            Debug.LogWarning("[BossHealthBarManager] Poise 或失衡条引用缺失，失衡条不可用");
        }

        Debug.Log("[BossHealthBarManager] 初始化完成，等待战斗开始");

    }

    [Header("失衡条引用（场景静态物体）")]
    [Tooltip("失衡值填充（黄色，血条下方）")]
    [SerializeField] private UnityEngine.UI.Image poiseFill;
    private Script.Base.BattleAttribute.Poise bossPoise;

    [Header("失衡条状态显示")]
    [Tooltip("失衡期恢复条的显示颜色（恒定，不闪烁）")]
    [SerializeField] private Color poiseRecoverColor = Color.white;

    private Color poiseBaseColor = Color.yellow;   // 常态填充色（Start 时从场景 Image 取）
    private bool wasImbalanced;                    // 上一帧是否失衡（捕捉"失衡刚结束"边沿）

    /// <summary>
    /// 失衡条显示（每帧轮询，语义=BOSS 剩余稳定度：满=稳定，空=失衡）：
    /// - 常态：削韧伤害按百分比即时扣条（fill = 1 - 累积削韧比例，右缘向左缩）；
    /// - 失衡期：条与失衡倒计时同步从空平滑充回满（大招压制暂停倒计时时同步冻结），
    ///   恒定白色（poiseRecoverColor）显示，不闪烁；
    /// - 失衡刚结束：颜色回黄、条回满，进入下一轮削韧累积。
    /// </summary>
    private void Update()
    {
        if (poiseFill == null || bossPoise == null) return;

        if (bossPoise.IsImbalanced)
        {
            wasImbalanced = true;
            // 充条与倒计时反向同步：剩余时间比例 1→0 对应 条 0→满
            float remaining = bossPoise.GetImbalanceRemainingRatio();
            poiseFill.fillAmount = 1f - remaining;
            poiseFill.color = poiseRecoverColor;
        }
        else if (wasImbalanced)
        {
            // 失衡刚结束的边沿：回黄 + 回满（Poise 已把累积值重置）
            wasImbalanced = false;
            poiseFill.color = poiseBaseColor;
            poiseFill.fillAmount = 1f - bossPoise.GetPoiseRatio();
        }
        else
        {
            // 常态：满=稳定；每次削韧命中即时按比例扣条
            poiseFill.fillAmount = 1f - bossPoise.GetPoiseRatio();
        }
    }

    // ===== 失衡冲击：失衡条旋转抖动 =====
    private Coroutine poiseShakeRoutine;

    /// <summary>
    /// 失衡触发：失衡条逆时针快速旋转一圈，0.4s，结束精确回正。
    /// 用 unscaled 时间驱动——全局慢放（timeScale=0.1）期间照常速度旋转。
    /// </summary>
    private void StartPoiseShake()
    {
        Debug.Log("[BossHealthBarManager] 失衡条旋转抖动开始（逆时针一圈 0.4s）");
        if (poiseShakeRoutine != null) StopCoroutine(poiseShakeRoutine);
        poiseShakeRoutine = StartCoroutine(PoiseShakeRoutine());
    }

    private IEnumerator PoiseShakeRoutine()
    {
        var rt = poiseFill != null ? poiseFill.transform.parent as RectTransform : null;   // PoiseBarBack
        if (rt == null) yield break;
        const float shakeDuration = 0.4f;
        const float shakeRadius = 22f;    // 摇摆半径（px）："一些"的幅度
        var origin = rt.anchoredPosition;
        float elapsed = 0f;
        while (elapsed < shakeDuration)
        {
            elapsed += Time.unscaledDeltaTime;
            float k = Mathf.Clamp01(elapsed / shakeDuration);
            // 摇摆一圈：圆心在原位下方 r 处，条（保持横置）从圆顶（原位）出发逆时针一整圈——
            // 路径：原位 → 左下 → 弧线过正下方 → 右下 → 回原位；半径包络中段全幅、首尾收拢
            float psi = (90f + 360f * k) * Mathf.Deg2Rad;
            float radius = shakeRadius * Mathf.Clamp01(Mathf.Sin(Mathf.PI * k) * 2.5f);
            var center = origin + new Vector2(0f, -shakeRadius);
            rt.anchoredPosition = center + new Vector2(Mathf.Cos(psi), Mathf.Sin(psi)) * radius;
            yield return null;
        }
        rt.anchoredPosition = origin;                                        // 精确回原位
    }

    /// <summary>
    /// BOSS死亡回调：延迟2秒隐藏血条
    /// </summary>
    private void OnBattleStart()
    {
        // 避免重复触发
        if (isBattleStarted)
        {
            return;
        }

        ShowBossHealthBar();
        isBattleStarted = true;

        // 失衡条随血条一同显示
        if (poiseFill != null)
        {
            poiseFill.transform.parent.gameObject.SetActive(true);
        }

        // 设置 Slider 的 maxValue 为 BOSS 的最大血量
        if (bossHealthSlider != null)
        {
            bossHealthSlider.maxValue = bossHealth.maxHealth;
        }

        UpdateHealthBarDisplay();

        Debug.Log("[BossHealthBarManager] BOSS血条已显示");
    }

    /// <summary>
    /// BOSS血量变化回调
    /// </summary>
    /// <param name="change">血量变化量</param>
    private void OnBossHealthChanged(int change)
    {
        // 双重保险：首次受伤也触发显示
        if (!isBattleStarted && change < 0)
        {
            OnBattleStart();
        }

        UpdateHealthBarDisplay(change);

        // 检查BOSS是否死亡
        if (bossHealth.IsDead() && !isBossDead)
        {
            OnBossDeath();
        }
    }

    /// <summary>
    /// 更新血条显示（同玩家逻辑：原条瞬间跟随，虚条立即补上被扣部分、停手后延迟平滑消退）
    /// </summary>
    private void UpdateHealthBarDisplay(int change = 0)
    {
        if (bossHealthSlider == null)
        {
            return;
        }

        // 虚血：SetCurrentValue 内部会先设置 Slider.value=当前血量，再驱动虚条
        if (healthGhost != null)
        {
            healthGhost.SetCurrentValue(bossHealth.GetCurrentHealth(), change);
        }
        else
        {
            bossHealthSlider.value = bossHealth.GetCurrentHealth();
        }

        Debug.Log($"[BossHealthBarManager] BOSS血量变化: {bossHealth.GetCurrentHealth()}/{bossHealth.maxHealth}");
    }

    /// <summary>
    /// BOSS死亡回调
    /// </summary>
    private void OnBossDeath()
    {
        isBossDead = true;

        // 延迟2秒隐藏血条
        Invoke(nameof(HideBossHealthBar), 2f);

        Debug.Log("[BossHealthBarManager] BOSS已死亡，准备隐藏血条");
    }

    /// <summary>
    /// 显示BOSS血条
    /// </summary>
    private void ShowBossHealthBar()
    {
        if (bossHealthBarContainer != null)
        {
            bossHealthBarContainer.SetActive(true);
        }
    }

    /// <summary>
    /// 隐藏BOSS血条
    /// </summary>
    private void HideBossHealthBar()
    {
        if (bossHealthBarContainer != null)
        {
            bossHealthBarContainer.SetActive(false);
        }
        // 失衡条（PoiseBarBack）在场景里是血条容器的【兄弟节点】，不是子物体——
        // 只关容器会把一条冻结的失衡条永远留在画面里（BOSS 死亡后失衡条不再恢复，见 Poise 死亡冻结）。
        // 死亡隐藏时一起收掉；容器自己就是父节点的情况已由上一行覆盖。
        if (poiseFill != null && poiseFill.transform.parent != null &&
            poiseFill.transform.parent.gameObject != bossHealthBarContainer)
        {
            poiseFill.transform.parent.gameObject.SetActive(false);
        }
    }

    private void OnDestroy()
    {
        // 取消事件订阅
        if (noticePlayer != null)
        {
            noticePlayer.OnBattleStart.RemoveListener(OnBattleStart);
        }

        if (bossHealth != null)
        {
            bossHealth.OnHealthChanged.RemoveListener(OnBossHealthChanged);
        }

        if (bossPoise != null)
        {
            bossPoise.OnImbalance.RemoveListener(StartPoiseShake);
        }
    }
}
