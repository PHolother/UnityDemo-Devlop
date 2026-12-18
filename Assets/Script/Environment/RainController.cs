using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// 场景下雨（2026-10-18）—— 运行时自建粒子系统，不依赖任何美术资产：雨丝贴图由脚本程序化生成。
///
/// 做法：
///   · 一个 ParticleSystem（StretchedBillboard：沿速度方向拉伸成细长雨丝），发射盒默认 60×18×60，
///     以跟随目标（默认玩家）为中心，始终罩住镜头可视范围；
///   · 贴图 = 程序化生成的「中间亮、两端渐隐」竖条，配合顶点色（startColor）出半透明冷色雨丝；
///   · prewarm 预热，进场景就是满屏雨，不会从 0 慢慢下起来；
///   · simulationSpace = World：雨滴留在世界空间，跟随目标移动时旧雨滴不会被拖着走。
/// 调参全部是 [SerializeField] + [Tooltip]（雨量 / 盒大小 / 下落速度 / 寿命 / 风 / 颜色 / 粗细 / 是否跟随）。
/// 安全：任何异常只 Debug.LogWarning，绝不影响战斗。
/// </summary>
public class RainController : MonoBehaviour
{
    [Header("雨量")]
    [Tooltip("每秒发射的雨滴数（总粒子数 ≈ 本值 × 寿命）。3200×1.1s ≈ 3500 个雨滴")]
    [SerializeField] private float emissionRate = 3200f;
    [Tooltip("粒子上限（防止调大雨量后爆显存）")]
    [SerializeField] private int maxParticles = 12000;
    [Tooltip("降雨盒尺寸（米，宽 × 高 × 长）：以跟随目标为中心，覆盖镜头可视范围")]
    [SerializeField] private Vector3 rainArea = new Vector3(60f, 18f, 60f);

    [Header("下落")]
    [Tooltip("雨滴下落速度（米/秒）：越大雨越急、雨丝越长")]
    [SerializeField] private float fallSpeed = 22f;
    [Tooltip("雨滴寿命（秒）：≈ 高度 ÷ 下落速度，太短会在半空消失")]
    [SerializeField] private float dropLifetime = 1.1f;
    [Tooltip("风：水平漂移速度（米/秒），让雨有斜度")]
    [SerializeField] private Vector3 wind = new Vector3(2f, 0f, 1.5f);

    [Header("外观")]
    [Tooltip("雨丝颜色（半透明冷白蓝；A 决定整体通透度）")]
    [SerializeField] private Color rainColor = new Color(0.62f, 0.72f, 0.9f, 0.35f);
    [Tooltip("雨丝粗细（米）")]
    [SerializeField] private float dropWidth = 0.015f;
    [Tooltip("雨丝拉伸倍率：长度 ≈ 速度 × 本值（22 × 0.05 ≈ 1.1m）")]
    [SerializeField] private float stretchVelocityScale = 0.05f;
    [Tooltip("整体亮度倍率（只乘 RGB，不改透明度：调亮不会把雨调成不透明的白条）")]
    [SerializeField] private float brightness = 1.4f;

    [Header("跟随")]
    [Tooltip("降雨盒是否跟随目标（默认开：玩家跑动时雨始终在头顶）")]
    [SerializeField] private bool followTarget = true;
    [Tooltip("跟随目标；留空则自动找 Player 标签物体，再不行用 Camera.main")]
    [SerializeField] private Transform target;
    [Tooltip("跟随目标的高度偏移（米）：盒心相对目标抬高这么多，避免雨只在脚下")]
    [SerializeField] private float heightOffset = 9f;

    private ParticleSystem rain;
    private ParticleSystemRenderer rainRenderer;
    private Material rainMaterial;
    private Texture2D rainTexture;
    private bool warned;

    private void Awake()
    {
        Build();
    }

    private void OnDestroy()
    {
        if (rainMaterial != null) Destroy(rainMaterial);
        if (rainTexture != null) Destroy(rainTexture);
    }

    private void Update()
    {
        if (rain == null) return;
        if (!followTarget) return;
        Transform t = ResolveTarget();
        if (t == null) return;
        rain.transform.position = t.position + Vector3.up * heightOffset;
    }

    private Transform ResolveTarget()
    {
        if (target != null) return target;
        try
        {
            GameObject p = GameObject.FindGameObjectWithTag("Player");
            if (p != null) { target = p.transform; return target; }
        }
        catch (System.Exception) { }
        if (Camera.main != null) target = Camera.main.transform;
        return target;
    }

    private void Build()
    {
        try
        {
            rainTexture = BuildStreakTexture(16, 96);
            rainMaterial = BuildRainMaterial(rainTexture);

            GameObject go = new GameObject("RainParticles");
            go.transform.SetParent(transform, false);
            go.transform.position = transform.position + Vector3.up * heightOffset;

            rain = go.AddComponent<ParticleSystem>();
            rain.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            ParticleSystem.MainModule main = rain.main;
            main.loop = true;
            main.prewarm = true;
            main.duration = 2f;
            main.startLifetime = dropLifetime;
            // Box 形状的发射方向不可控 ⇒ 不使用 startSpeed，下落完全由 VelocityOverLifetime 决定（世界空间）
            main.startSpeed = 0f;
            main.startSize = dropWidth;
            Color dropColor = rainColor;   // 只乘 RGB：alpha 保持不变
            dropColor.r *= Mathf.Max(0f, brightness);
            dropColor.g *= Mathf.Max(0f, brightness);
            dropColor.b *= Mathf.Max(0f, brightness);
            main.startColor = dropColor;
            main.maxParticles = Mathf.Max(64, maxParticles);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.gravityModifier = 0f;
            main.scalingMode = ParticleSystemScalingMode.Local;

            ParticleSystem.EmissionModule emission = rain.emission;
            emission.enabled = true;
            emission.rateOverTime = emissionRate;

            ParticleSystem.ShapeModule shape = rain.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = rainArea;

            ParticleSystem.VelocityOverLifetimeModule vol = rain.velocityOverLifetime;
            vol.enabled = true;
            vol.space = ParticleSystemSimulationSpace.World;
            vol.x = new ParticleSystem.MinMaxCurve(wind.x);
            vol.y = new ParticleSystem.MinMaxCurve(-fallSpeed);   // 垂直下落
            vol.z = new ParticleSystem.MinMaxCurve(wind.z);

            rainRenderer = go.GetComponent<ParticleSystemRenderer>();
            rainRenderer.renderMode = ParticleSystemRenderMode.Stretch; // 沿速度方向拉伸（雨丝）
            rainRenderer.velocityScale = stretchVelocityScale;
            rainRenderer.lengthScale = 1f;
            rainRenderer.alignment = ParticleSystemRenderSpace.View;
            rainRenderer.shadowCastingMode = ShadowCastingMode.Off;
            rainRenderer.receiveShadows = false;
            rainRenderer.sharedMaterial = rainMaterial;

            rain.Play(false);
        }
        catch (System.Exception e)
        {
            if (!warned)
            {
                warned = true;
                Debug.LogWarning("[RainController] 降雨系统创建失败（场景将没有雨）：" + e.Message, this);
            }
        }
    }

    /// <summary>URP 粒子透明材质（顶点色 × 贴图 alpha）。</summary>
    private static Material BuildRainMaterial(Texture2D tex)
    {
        Shader sh = Shader.Find("Universal Render Pipeline/Particles/Unlit");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Unlit");
        Material m = new Material(sh);
        if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", tex);
        if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", tex);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", Color.white);
        if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);
        if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
        if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
        if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
        if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
        if (m.HasProperty("_Cull")) m.SetInt("_Cull", (int)CullMode.Off);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.DisableKeyword("_ALPHATEST_ON");
        m.renderQueue = 3000;
        return m;
    }

    /// <summary>
    /// 程序化雨丝贴图：竖直方向中间亮、两端渐隐（v 沿雨丝长度），水平方向软边（u 沿宽度）。
    /// 给 StretchedBillboard 用 ⇒ 画面上是一条细长、端部渐隐的雨丝。
    /// </summary>
    private static Texture2D BuildStreakTexture(int w, int h)
    {
        w = Mathf.Clamp(w, 2, 64);
        h = Mathf.Clamp(h, 8, 256);
        Texture2D tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        tex.name = "RainStreakTex";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;

        Color[] px = new Color[w * h];
        for (int y = 0; y < h; y++)
        {
            float v = (y + 0.5f) / h;                       // 0 = 尾，1 = 头
            float along = Mathf.Sin(Mathf.PI * v);          // 两端 0、中间 1
            along = Mathf.Pow(Mathf.Clamp01(along), 0.6f);
            for (int x = 0; x < w; x++)
            {
                float u = (x + 0.5f) / w * 2f - 1f;         // -1..1
                float across = Mathf.Pow(Mathf.Clamp01(1f - Mathf.Abs(u)), 1.6f);
                float a = Mathf.Clamp01(along * across);
                px[y * w + x] = new Color(1f, 1f, 1f, a);
            }
        }
        tex.SetPixels(px);
        tex.Apply(false, false);
        return tex;
    }
}
