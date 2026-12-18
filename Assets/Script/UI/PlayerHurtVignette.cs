using System;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 玩家受伤屏幕红晕（受伤反馈；替代早期的受击粒子方案）。
///
/// 行为：受伤瞬间屏幕四周一圈变红，随后平滑快速淡出。
///   · 数据源 = Health.OnHealthChanged 的负 delta（回血/死亡被过滤；格挡与招架不掉血 ⇒ 天然不触发）
///   · 强度 = max(本次强度, 当前强度)，再按 fadeDuration 线性衰减 —— 受击 i-frame 内的后续命中
///     已在 CombatHandler.HandleHitEx / Health.TakeDamage 两处过滤；但翻滚/大招等其它无敌源、
///     以及同一帧多段结算仍可能连发事件，若每次受击都重播淡出动画，多段连击会抽搐；叠加+衰减是硬要求。
///   · 衰减用 unscaledDeltaTime：卡肉（animator.speed=0）与失衡慢放（timeScale=0.1）都不冻住红晕。
///
/// 表现层：运行时自建一个 Screen Space - Overlay 画布 + 全屏 RawImage（径向渐变红图，
/// 图由脚本按 coverage/edgePower 生成）。选 UI 而不是 URP Volume 的 Vignette，原因：
///   ① 大招会切到运行时创建的 UltimateCamera，Overlay 画布不受相机切换影响；
///   ② Global Volume(SampleSceneProfile) 的 Vignette/ColorAdjustments 通道留给未实施的大招压暗，避免互相抢。
///
/// 零接线：不需要在场景里挂物体 —— PlayerHurtController 受伤时调用 FlashDamage() 自动建实例；
/// 也可以手动把本组件拖到任意物体上（Awake 会注册为唯一实例，不会重复建画布）。
/// 安全：任何异常只 Debug.LogWarning，绝不影响受击/战斗链路。
/// </summary>
public class PlayerHurtVignette : MonoBehaviour
{
    [Header("强度")]
    [Tooltip("满强度时的峰值透明度（0.5 ≈ 边缘明显但不盖住画面中心）")]
    [Range(0f, 1f)] [SerializeField] private float peakAlpha = 0.5f;
    [Tooltip("「打满」所需伤害（点）：单次受到该伤害即视为满强度。玩家满血 250、BOSS 单刀约 20~40")]
    [SerializeField] private float damageForFull = 30f;
    [Tooltip("最低强度：只掉 1 点血也给一点反馈（0 = 完全按伤害线性）")]
    [Range(0f, 1f)] [SerializeField] private float minIntensity = 0.3f;

    [Header("节奏")]
    [Tooltip("从峰值淡出到 0 的时长（秒）。真实时间：不受卡肉 0.08s 与失衡慢放 0.1x 影响。" +
             "2026-10-16 用户反馈原值太短 ⇒ 已按原版 3 倍改为 0.66（原 0.22）")]
    [SerializeField] private float fadeDuration = 0.66f;

    [Header("外观")]
    [Tooltip("红晕颜色（只用 RGB，A 由强度决定）")]
    [SerializeField] private Color color = new Color(0.7f, 0.02f, 0.02f, 1f);
    [Tooltip("边缘羽化指数：越大红区越窄、越贴屏幕边")]
    [Range(0.5f, 8f)] [SerializeField] private float edgePower = 2.2f;
    [Tooltip("向内覆盖比例：0.55 = 只覆盖外圈约 45%，画面中心永远透明")]
    [Range(0.3f, 1f)] [SerializeField] private float coverage = 0.55f;
    [Tooltip("红图分辨率：红晕是低频渐变，128 足够（越小越省）")]
    [SerializeField] private int textureSize = 128;
    [Tooltip("画布排序层级：要高于场景 HUD（0），但要低于首尾流程画布（GameFlow = 200），" +
             "否则死亡结算的黑框/YOU DIED 会被红晕压住")]
    [SerializeField] private int sortingOrder = 150;

    // ---------------------------------------------------------------- 运行时
    private RawImage image;
    private Texture2D texture;
    private float intensity;        // 0~1：受击时被顶上去，然后线性衰减
    private float appliedAlpha = -1f;
    private bool built;
    private bool warnedBuildFail;

    private static PlayerHurtVignette instance;

    /// <summary>当前是否有存活实例（供外部查询，避免无效建画布）。</summary>
    public static bool Exists => instance != null;

    private void Awake()
    {
        if (instance == null) instance = this;
        Build();
    }

    private void OnDestroy()
    {
        if (instance == this) instance = null;
        if (texture != null) Destroy(texture);
    }

    private void Update()
    {
        if (intensity <= 0f) return;
        float step = Time.unscaledDeltaTime / Mathf.Max(fadeDuration, 0.01f);
        intensity = Mathf.Max(0f, intensity - step);
        ApplyAlpha();
    }

    /// <summary>受伤调用入口：damage = 实际掉血量（正数）。强度取 max，不重播。</summary>
    public void Flash(float damage)
    {
        try
        {
            float k = damageForFull > 0.01f ? damage / damageForFull : 1f;
            float strength = Mathf.Clamp01(Mathf.Max(minIntensity, k));
            if (strength > intensity) intensity = strength;
            if (!built) Build();
            ApplyAlpha();
        }
        catch (Exception e)
        {
            Debug.LogWarning("[PlayerHurtVignette] 红晕更新失败（已忽略）：" + e.Message, this);
        }
    }

    // ---------------------------------------------------------------- 构建
    /// <summary>运行时自建 Overlay 画布 + 全屏 RawImage（幂等；失败只警告）。</summary>
    private void Build()
    {
        if (built) return;
        try
        {
            GameObject canvasGo = new GameObject("HurtVignetteCanvas", typeof(Canvas), typeof(CanvasScaler));
            canvasGo.transform.SetParent(transform, false);

            Canvas canvas = canvasGo.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = sortingOrder;

            CanvasScaler scaler = canvasGo.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;

            GameObject imgGo = new GameObject("Vignette", typeof(RawImage));
            imgGo.transform.SetParent(canvasGo.transform, false);

            image = imgGo.GetComponent<RawImage>();
            image.raycastTarget = false;          // 绝不挡输入
            texture = BuildRadialTexture();
            image.texture = texture;

            RectTransform rt = image.rectTransform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            built = true;
            ApplyAlpha();
        }
        catch (Exception e)
        {
            built = false;
            if (!warnedBuildFail)
            {
                warnedBuildFail = true;
                Debug.LogWarning("[PlayerHurtVignette] 红晕画布创建失败（受伤反馈降级为无红晕）：" + e.Message, this);
            }
        }
    }

    /// <summary>生成径向渐变红图：中心 alpha=0，越靠边越大（角落=1）。
    /// 用 1:1 方形贴图铺满 16:9 屏幕 ⇒ 观感是椭圆红晕，这是常见做法。</summary>
    private Texture2D BuildRadialTexture()
    {
        int n = Mathf.Clamp(textureSize, 16, 512);
        Texture2D tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
        tex.name = "HurtVignetteTex";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        float inner = 1f - Mathf.Clamp01(coverage); // 中心透明半径（归一化，1 = 屏幕边中）
        Color[] px = new Color[n * n];
        for (int y = 0; y < n; y++)
        {
            float fy = (y + 0.5f) / n * 2f - 1f;
            for (int x = 0; x < n; x++)
            {
                float fx = (x + 0.5f) / n * 2f - 1f;
                float r = Mathf.Sqrt(fx * fx + fy * fy);
                float a = Mathf.Pow(Mathf.InverseLerp(inner, 1f, r), edgePower);
                px[y * n + x] = new Color(1f, 1f, 1f, a);
            }
        }
        tex.SetPixels(px);
        tex.Apply(false, false);
        return tex;
    }

    /// <summary>把强度写进 RawImage 颜色（只在变化时写，避免每帧脏 UI）。</summary>
    private void ApplyAlpha()
    {
        if (image == null) return;
        float a = Mathf.Clamp01(intensity * peakAlpha);
        if (Mathf.Abs(a - appliedAlpha) < 0.002f) return;
        appliedAlpha = a;
        image.color = new Color(color.r, color.g, color.b, a);
        image.enabled = a > 0.001f; // 全透明时不绘制，零开销
    }

    // ---------------------------------------------------------------- 静态入口
    /// <summary>取唯一实例（没有就建一个独立物体承载，零接线）。</summary>
    public static PlayerHurtVignette Ensure()
    {
        if (instance != null) return instance;
        try
        {
            GameObject go = new GameObject("HurtVignette");
            instance = go.AddComponent<PlayerHurtVignette>();
        }
        catch (Exception e)
        {
            Debug.LogWarning("[PlayerHurtVignette] 实例创建失败（已忽略）：" + e.Message);
        }
        return instance;
    }

    /// <summary>受伤反馈入口：damage = 实际掉血量（正数）。内部全程 null 守卫 + try/catch。</summary>
    public static void FlashDamage(float damage)
    {
        if (damage <= 0f) return;
        PlayerHurtVignette v = Ensure();
        if (v != null) v.Flash(damage);
    }
}