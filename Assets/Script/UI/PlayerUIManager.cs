using UnityEngine;
using UnityEngine.UI;
using Script.Base.BattleAttribute;

/// <summary>
/// 玩家UI管理器
/// 负责更新玩家的血量、法力UI显示
/// </summary>
public class PlayerUIManager : MonoBehaviour
{
    [Header("UI引用")]
    [Tooltip("血量条Slider")]
    [SerializeField] private Slider healthSlider;

    [Tooltip("法力条Slider")]
    [SerializeField] private Slider manaSlider;

    [Tooltip("体力条Slider")]
    [SerializeField] private Slider staminaSlider;

    [Header("玩家属性组件引用")]
    [Tooltip("玩家的BattleAttributes组件（统一管理器）")]
    [SerializeField] public BattleAttributes battleAttributes;

    [Header("虚条（延迟衰减）配置")]
    [Tooltip("虚条开始消退前的延迟（秒）：此时间内不再被扣才消退（由 PlayerConfig.xlsx PlayerAttribute 的 ghostFadeDelay 配置）")]
    public float ghostFadeDelay = 1f;
    [Tooltip("虚条每秒消退量（由 PlayerConfig.xlsx PlayerAttribute 的 ghostFadeRate 配置）")]
    public float ghostFadeRate = 20f;

    [Header("法力 UI")]
    [Tooltip("法力条下线开关（2026-09-27 定案：单资源战意驱动）。true=隐藏法力条，组件保留可随时恢复")]
    [SerializeField] private bool hideManaUI = true;

    // 内部字段
    private Health playerHealth;
    private Mana playerMana;
    private Stamina playerStamina;
    private Script.Base.BattleAttribute.BattleWill playerWill;

    // 虚条（延迟衰减）组件：血/蓝/体力各一
    private DelayedBar healthGhost;
    private DelayedBar manaGhost;
    private DelayedBar staminaGhost;

    // 战意 UI（右下角，运行时动态创建）：环形双层 + 中心圆图标
    private UnityEngine.UI.Image willRingLayer1;
    private UnityEngine.UI.Image willRingLayer2;
    private UnityEngine.UI.Image willIconFill;

    // 突刺技能 UI（大招图标左侧小圆球）：灰基底+黄充能填充+右上角层数
    private UnityEngine.UI.Image skillIconFill;
    private UnityEngine.UI.Text skillChargeText;
    private PlayerSkill skillAttackRef; // 突刺技能组件（充能进度/层数 UI）

    private void Awake()
    {
        // 只验证 battleAttributes 是否为 null
        if (battleAttributes == null)
        {
            Debug.LogError("[PlayerUIManager] 未设置玩家的BattleAttributes组件！");
            return;
        }
    }

    private void Start()
    {
        // 在 Start 中获取组件引用（确保 BattleAttributes.Awake 已执行）
        playerHealth = battleAttributes.Health;
        playerMana = battleAttributes.Mana;
        playerStamina = battleAttributes.Stamina;

        if (playerHealth == null)
        {
            Debug.LogError("[PlayerUIManager] BattleAttributes中未找到Health组件！");
            return;
        }

        // 订阅事件
        playerHealth.OnHealthChanged.AddListener(UpdateHealthBar);

        if (playerMana != null)
        {
            playerMana.OnManaChanged.AddListener(UpdateManaBar);
            // 法力 UI 下线（2026-09-27 定案：单资源战意驱动）——组件与更新逻辑保留，
            // 仅隐藏条体；日后恢复把 hideManaUI 关掉即可。
            if (hideManaUI && manaSlider != null)
            {
                manaSlider.gameObject.SetActive(false);
            }
        }

        if (playerStamina != null)
        {
            // 体力条未在场景配置时动态创建（血条下方，黄色）。运行时创建绕开场景序列化
            // 的 RectTransform 值丢失问题，每次 Play 都按血条位置重建。
            if (staminaSlider == null && healthSlider != null)
            {
                staminaSlider = CreateStaminaSlider();
            }
            // 体力恢复是逐帧平滑增长的，每帧直接同步 UI（消耗瞬间由事件触发立即刷新）
            playerStamina.OnStaminaChanged.AddListener(UpdateStaminaBar);
        }

        // 血条在体力条上方（PlayerUIPanel 挂 VerticalLayoutGroup，子物体按兄弟序垂直排列，
        // 场景 offsets 只是布局产物）。曾因血条删除后重挂排到末尾、显示在体力条下方——
        // 这里强制兄弟序 Health 在 Stamina 之前，游戏内顺序始终正确。
        if (healthSlider != null && staminaSlider != null
            && healthSlider.transform.GetSiblingIndex() > staminaSlider.transform.GetSiblingIndex())
        {
            healthSlider.transform.SetSiblingIndex(staminaSlider.transform.GetSiblingIndex());
        }

        // 战意 UI（右下角环形双层 + 中心圆图标）与战意组件接线
        playerWill = battleAttributes.BattleWill;
        if (playerWill != null)
        {
            CreateBattleWillUI();
            playerWill.OnWillChanged.AddListener(UpdateWillUI);
            UpdateWillUI(0f);
        }

        // 突刺技能图标（大招左侧小圆球，同款式）
        skillAttackRef = battleAttributes.transform.root.GetComponent<PlayerSkill>();
        if (skillAttackRef != null)
        {
            CreateSkillIconUI();
        }

        // 初始化虚条（延迟衰减）：血浅红 / 蓝浅蓝 / 体力浅黄（半透明）
        // 配置（消退延迟/速度）来自 PlayerConfig.xlsx PlayerAttribute 的 ghostFadeDelay/ghostFadeRate
        if (healthSlider != null)
        {
            healthGhost = healthSlider.gameObject.AddComponent<DelayedBar>();
            healthGhost.ApplyGhostColor(new Color(1f, 0.6f, 0.6f, 0.5f));
            healthGhost.Configure(ghostFadeDelay, ghostFadeRate);
        }
        if (manaSlider != null)
        {
            manaGhost = manaSlider.gameObject.AddComponent<DelayedBar>();
            manaGhost.ApplyGhostColor(new Color(0.6f, 0.75f, 1f, 0.5f));
            manaGhost.Configure(ghostFadeDelay, ghostFadeRate);
        }
        if (staminaSlider != null)
        {
            staminaGhost = staminaSlider.gameObject.AddComponent<DelayedBar>();
            staminaGhost.ApplyGhostColor(new Color(1f, 0.95f, 0.6f, 0.5f));
            staminaGhost.Configure(ghostFadeDelay, ghostFadeRate);
        }

        // 初始化UI
        InitializeUI();

        Debug.Log("[PlayerUIManager] 初始化完成");
    }

    private void Update()
    {
        // 技能充能是连续进度，逐帧刷新（战意走事件驱动，这里只有技能图标）
        if (skillIconFill != null && skillAttackRef != null)
        {
            skillIconFill.fillAmount = skillAttackRef.SkillChargeProgress;
            if (skillChargeText != null)
            {
                int stored = skillAttackRef.SkillStored;
                skillChargeText.text = stored >= 1 ? stored.ToString() : "";
            }
        }
    }

    /// <summary>
    /// 初始化UI显示
    /// </summary>
    private void InitializeUI()
    {
        if (healthSlider != null && playerHealth != null)
        {
            healthSlider.maxValue = playerHealth.maxHealth;
            healthSlider.value = playerHealth.GetCurrentHealth();
            Debug.Log($"[PlayerUIManager] 血条初始化: {playerHealth.GetCurrentHealth()}/{playerHealth.maxHealth}");
        }

        if (manaSlider != null && playerMana != null)
        {
            manaSlider.maxValue = playerMana.maxMana;
            manaSlider.value = playerMana.GetCurrentMana();
            Debug.Log($"[PlayerUIManager] 法力条初始化: {playerMana.GetCurrentMana()}/{playerMana.maxMana}");
        }

        if (staminaSlider != null && playerStamina != null)
        {
            staminaSlider.maxValue = playerStamina.maxStamina;
            staminaSlider.value = playerStamina.GetCurrentStamina();
            Debug.Log($"[PlayerUIManager] 体力条初始化: {playerStamina.GetCurrentStamina():0.#}/{playerStamina.maxStamina:0.#}");
        }
    }

    /// <summary>
    /// 更新血条显示
    /// </summary>
    /// <param name="change">血量变化量（负=扣血）</param>
    private void UpdateHealthBar(int change)
    {
        if (healthSlider == null || playerHealth == null)
        {
            return;
        }

        // 原条瞬间 + 虚条补/消退
        if (healthGhost != null)
        {
            healthGhost.SetCurrentValue(playerHealth.GetCurrentHealth(), change);
        }
        else
        {
            healthSlider.value = playerHealth.GetCurrentHealth();
        }
        Debug.Log($"[PlayerUIManager] 血量变化: {change}, 当前: {playerHealth.GetCurrentHealth()}/{playerHealth.maxHealth}");
    }

    /// <summary>
    /// 更新法力条显示
    /// </summary>
    /// <param name="change">法力变化量（负=消耗）</param>
    private void UpdateManaBar(int change)
    {
        if (manaSlider == null || playerMana == null)
        {
            return;
        }

        if (manaGhost != null)
        {
            manaGhost.SetCurrentValue(playerMana.GetCurrentMana(), change);
        }
        else
        {
            manaSlider.value = playerMana.GetCurrentMana();
        }
        Debug.Log($"[PlayerUIManager] 法力变化: {change}, 当前: {playerMana.GetCurrentMana()}/{playerMana.maxMana}");
    }

    /// <summary>
    /// 动态创建体力条（血条下方，黄色填充）。
    /// 场景未配置 staminaSlider 时在 Start 调用——运行时创建绕开场景序列化
    /// 的 RectTransform 值丢失问题，每次 Play 按血条位置重建。
    /// 定位用 offsetMin/offsetMax（绝对偏移）：anchoredPosition/sizeDelta 在
    /// Slider 初始化后设置会被 offset 覆盖（实测 pos/size 被重置为 0）。
    /// （2026-09-27：基准从法力条改为血条——法力 UI 已下线。）
    /// </summary>
    private Slider CreateStaminaSlider()
    {
        if (healthSlider == null) return null;
        var healthRt = healthSlider.GetComponent<RectTransform>();
        if (healthRt == null) return null;

        // 父 = 血条的父（PlayerUIPanel）
        var parent = healthRt.parent;
        if (parent == null) return null;

        var stamGo = new GameObject("StaminaBarSlider", typeof(RectTransform));
        stamGo.transform.SetParent(parent, false);
        var stamRt = stamGo.GetComponent<RectTransform>();
        // 锚点与血条一致
        stamRt.anchorMin = healthRt.anchorMin;
        stamRt.anchorMax = healthRt.anchorMax;
        stamRt.pivot = healthRt.pivot;

        // 先建 Fill（黄色），再挂 Slider 并关联 fillRect，最后设 offset（顺序关键：
        // Slider OnEnable 初始化时不重置已设置的 RectTransform）
        var fillGo = new GameObject("Fill", typeof(RectTransform));
        fillGo.transform.SetParent(stamGo.transform, false);
        var fillRt = fillGo.GetComponent<RectTransform>();
        fillRt.anchorMin = Vector2.zero;
        fillRt.anchorMax = Vector2.one;
        fillRt.offsetMin = Vector2.zero;
        fillRt.offsetMax = Vector2.zero;
        var fillImg = fillGo.AddComponent<UnityEngine.UI.Image>();
        fillImg.color = new Color(1f, 0.85f, 0.2f, 1f);

        // Slider
        var slider = stamGo.AddComponent<Slider>();
        slider.fillRect = fillRt;
        slider.minValue = 0f;
        slider.maxValue = 100f;
        slider.value = 100f;
        slider.interactable = false;

        // 最后定位：体力条 = 血条下方（血条 offsetMin.y 往下偏移"血条高+间隔"）。
        float barHeight = 20f;
        float gap = 5f;
        float healthHeight = healthRt.offsetMax.y - healthRt.offsetMin.y;
        if (healthHeight <= 0f) healthHeight = 25f;
        float stamMinY = healthRt.offsetMin.y - healthHeight - gap;
        float stamMaxY = stamMinY + barHeight;
        stamRt.offsetMin = new Vector2(healthRt.offsetMin.x, stamMinY);
        stamRt.offsetMax = new Vector2(healthRt.offsetMax.x, stamMaxY);

        return slider;
    }

    /// <summary>
    /// 动态创建战意 UI（正中间底部，留边界）：取消双环，只做中心圆的填充充能——
    /// 第一层红色逐渐填充（0~100%），满后第二层淡蓝填充覆盖（100~200%），蓝满即 200%。
    /// 贴图（实心圆）来自 Resources/UI/WillCircle。
    /// </summary>
    private void CreateBattleWillUI()
    {
        UnityEngine.Canvas canvas = GetComponentInParent<UnityEngine.Canvas>();
        if (canvas == null) return;

        Sprite circle = Resources.Load<Sprite>("UI/WillCircle");
        if (circle == null)
        {
            Debug.LogError("[PlayerUIManager] 缺少 Resources/UI/WillCircle 贴图，战意 UI 未创建");
            return;
        }

        var rootGo = new GameObject("BattleWillUI", typeof(RectTransform));
        rootGo.transform.SetParent(canvas.transform, false);
        var rootRt = rootGo.GetComponent<RectTransform>();
        rootRt.anchorMin = new Vector2(0.5f, 0f);
        rootRt.anchorMax = new Vector2(0.5f, 0f);
        rootRt.pivot = new Vector2(0.5f, 0.5f);
        rootRt.anchoredPosition = new Vector2(0f, 115f); // 底部中央，往上留边界
        rootRt.sizeDelta = new Vector2(132f, 132f); // 原 170 的 60% 面积

        // 三层同尺寸圆（血条式显示逻辑）：灰基底（fill=1 常驻，未充能区显示）→
        // 红 fill（第一层 0~100%，火焰红：取自 100% 档刀焰附魔 Flames/Smoke/Sparks 的暖红色）→
        // 淡蓝 fill（第二层 100~200%，覆盖同位：取自 200% 档冰蓝附魔 Particles/Goo 的亮蓝调淡）。
        UnityEngine.UI.Image iconBack = CreateCircleImage(rootRt, "WillIconBack", circle, new Color(0.35f, 0.35f, 0.35f, 1f), 132f, null, 1f);
        willRingLayer1 = CreateCircleImage(rootRt, "WillIconLayer1", circle, new Color(1f, 0.3f, 0.1f, 1f), 132f, iconBack);
        willRingLayer2 = CreateCircleImage(rootRt, "WillIconLayer2", circle, new Color(0.55f, 0.72f, 1f, 1f), 132f, iconBack);
        willIconFill = willRingLayer1;
    }

    /// <summary>创建中心圆图标（back 非空时作为其子物体，fill 模式垂直自下而上）。fill 初始填充量。</summary>
    private UnityEngine.UI.Image CreateCircleImage(UnityEngine.RectTransform parent, string name, Sprite sprite, Color color, float size, UnityEngine.UI.Image back, float fill = 1f)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(back != null ? back.transform : parent, false);
        var rt = go.GetComponent<RectTransform>();
        if (back != null)
        {
            // 子物体：与父同尺寸（血条式：基底与填充同面积），居中拉满
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
        }
        else
        {
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = new Vector2(size, size);
        }
        var img = go.AddComponent<UnityEngine.UI.Image>();
        img.sprite = sprite;
        img.color = color;
        img.type = UnityEngine.UI.Image.Type.Filled;
        img.fillMethod = UnityEngine.UI.Image.FillMethod.Vertical;
        img.fillOrigin = (int)UnityEngine.UI.Image.OriginVertical.Bottom;
        img.fillAmount = fill;
        img.raycastTarget = false;
        return img;
    }

    /// <summary>
    /// 动态创建突刺技能图标（大招图标左侧小圆球，同款式：灰基底+黄填充），
    /// 右上角数字=已存层数。位置随大招图标尺寸推导。
    /// </summary>
    private void CreateSkillIconUI()
    {
        UnityEngine.Canvas canvas = GetComponentInParent<UnityEngine.Canvas>();
        if (canvas == null) return;
        Sprite circle = Resources.Load<Sprite>("UI/WillCircle");
        if (circle == null) return;

        var rootGo = new GameObject("SkillIconUI", typeof(RectTransform));
        rootGo.transform.SetParent(canvas.transform, false);
        var rootRt = rootGo.GetComponent<RectTransform>();
        rootRt.anchorMin = new Vector2(0.5f, 0f);
        rootRt.anchorMax = new Vector2(0.5f, 0f);
        rootRt.pivot = new Vector2(0.5f, 0.5f);
        rootRt.anchoredPosition = new Vector2(-122f, 115f); // 大招图标（0,115,132）左侧，间隙16
        rootRt.sizeDelta = new Vector2(80f, 80f);

        // 灰基底（fill=1 常驻）+ 黄填充（当前充能进度）
        UnityEngine.UI.Image iconBack = CreateCircleImage(rootRt, "SkillIconBack", circle, new Color(0.35f, 0.35f, 0.35f, 1f), 80f, null, 1f);
        skillIconFill = CreateCircleImage(rootRt, "SkillIconFill", circle, new Color(1f, 0.8f, 0.2f, 1f), 80f, iconBack);

        // 右上角层数数字
        var textGo = new GameObject("SkillChargeText", typeof(RectTransform));
        textGo.transform.SetParent(rootRt, false);
        var trt = textGo.GetComponent<RectTransform>();
        trt.anchorMin = new Vector2(1f, 1f);
        trt.anchorMax = new Vector2(1f, 1f);
        trt.pivot = new Vector2(0.5f, 0.5f);
        trt.anchoredPosition = new Vector2(6f, -4f);
        trt.sizeDelta = new Vector2(40f, 40f);
        skillChargeText = textGo.AddComponent<UnityEngine.UI.Text>();
        skillChargeText.font = GetBuiltinFont();
        skillChargeText.fontSize = 30;
        skillChargeText.fontStyle = UnityEngine.FontStyle.Bold;
        skillChargeText.color = Color.white;
        skillChargeText.alignment = TextAnchor.MiddleCenter;
        skillChargeText.raycastTarget = false;
        skillChargeText.text = "";
    }

    /// <summary>内置字体（LegacyRuntime 优先，老版本回退 Arial）。</summary>
    private Font GetBuiltinFont()
    {
        Font f = null;
        try { f = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); } catch (System.Exception) { }
        if (f == null) f = Resources.GetBuiltinResource<Font>("Arial.ttf");
        return f;
    }

    /// <summary>
    /// 刷新战意 UI：第一层红填充 0~100%，第二层淡蓝覆盖 100~200%。
    /// </summary>
    private void UpdateWillUI(float change)
    {
        if (playerWill == null || willRingLayer1 == null) return;
        willRingLayer1.fillAmount = playerWill.GetLayer1Ratio();
        willRingLayer2.fillAmount = playerWill.GetLayer2Ratio();
    }

    /// <summary>
    /// 更新体力条显示。消耗是瞬间的（事件触发立即刷新）；恢复是逐帧平滑增长
    /// （Stamina.Update 每帧触发事件，UI 平滑跟进）。
    /// </summary>
    /// <param name="change">体力变化量（负=消耗，正=恢复）</param>
    private void UpdateStaminaBar(float change)
    {
        if (staminaSlider == null || playerStamina == null)
        {
            return;
        }

        if (staminaGhost != null)
        {
            staminaGhost.SetCurrentValue(playerStamina.GetCurrentStamina(), change);
        }
        else
        {
            staminaSlider.value = playerStamina.GetCurrentStamina();
        }
    }

    private void OnDestroy()
    {
        // 取消事件订阅
        if (playerHealth != null)
        {
            playerHealth.OnHealthChanged.RemoveListener(UpdateHealthBar);
        }

        if (playerMana != null)
        {
            playerMana.OnManaChanged.RemoveListener(UpdateManaBar);
        }

        if (playerStamina != null)
        {
            playerStamina.OnStaminaChanged.RemoveListener(UpdateStaminaBar);
        }

        if (playerWill != null)
        {
            playerWill.OnWillChanged.RemoveListener(UpdateWillUI);
        }
    }
}
