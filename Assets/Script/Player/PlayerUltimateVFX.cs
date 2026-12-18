using System.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

/// <summary>
/// 大招视觉补充（2026-10-18）—— 挂在玩家根物体上，不侵入 PlayerUltimateSkill 协程。
///
/// ① 场景变黑：大招期间自建一个高优先级 Global Volume（运行时 VolumeProfile，不碰场景里既有的
///    SampleSceneProfile，避免把资产改脏），用 ColorAdjustments（曝光/饱和度/对比度/冷色滤镜）
///    + Vignette 把整个画面压暗；进入淡入、结束淡出，全程走 unscaledDeltaTime（卡肉/慢放也照常渐变）。
/// ② 每次位移带细线：乱舞 16 段穿斩 + 收尾冲刺，每段位移在世界空间留一道白色细线（LineRenderer，
///    约 1 秒内淡出销毁），同时本体挂一根细拖尾（TrailRenderer）让位移过程本身连贯可见。
///
/// 音频（变闷/回声/BGM 消失/雨声放大）不在这里：它由 PlayerUltimateSkill 显式 Begin/End 驱动
/// （尾段伤害结算就恢复，比 isUltimate 早约 2s），见 AudioManager.BeginUltimateAudio()。
///
/// 驱动方式：每帧轮询 PlayerUltimateSkill.IsUltimateActive + 本体的逐帧位移量（速度阈值 + 瞬移过滤），
/// 因此不需要在大招协程里插任何调用；调参全部是 [SerializeField]。
/// 安全：任何异常只 Debug.LogWarning，绝不影响大招演出/战斗链路。
/// </summary>
public class PlayerUltimateVFX : MonoBehaviour
{
    [Header("触发来源")]
    [Tooltip("大招组件；留空则自动取本物体上的 PlayerUltimateSkill")]
    [SerializeField] private PlayerUltimateSkill ultimate;

    // ================================================================ ① 场景变黑
    [Header("① 场景变黑（大招期间）")]
    [Tooltip("总开关：取消勾选 = 大招不压暗画面")]
    [SerializeField] private bool darkenScene = true;
    [Tooltip("曝光补偿（EV）：-1 = 亮度减半，-2.2 ≈ 暗到原来的 1/5。负得越多越黑")]
    [SerializeField] private float darkenPostExposure = -2.2f;
    [Tooltip("饱和度偏移（-100~100）：负值让画面褪色，白色细线更跳")]
    [SerializeField] private float darkenSaturation = -45f;
    [Tooltip("对比度偏移（-100~100）：略微提高对比，暗部更暗")]
    [SerializeField] private float darkenContrast = 12f;
    [Tooltip("颜色滤镜（压暗同时偏冷色，衬托白线）")]
    [SerializeField] private Color darkenColorFilter = new Color(0.82f, 0.86f, 1f, 1f);
    [Tooltip("暗角强度（0~1）：大招期间四周压得更暗")]
    [Range(0f, 1f)] [SerializeField] private float darkenVignette = 0.45f;
    [Tooltip("变暗渐变时长（秒，真实时间）。≈大招蓄力时长 2.17s ⇒ 蓄力全程画面逐渐变暗、斩击开始前刚好到最暗（2026-10-18 用户定案：原 0.45s 瞬黑太快）")]
    [SerializeField] private float darkenFadeIn = 2f;
    [Tooltip("恢复亮度渐变时长（秒，真实时间）")]
    [SerializeField] private float darkenFadeOut = 0.8f;

    // ================================================================ ② 位移细线
    [Header("② 位移细线（世界空间残留）")]
    [Tooltip("总开关：每次位移是否在世界里留一道细线")]
    [SerializeField] private bool dashLine = true;
    [Tooltip("★残影轨迹模式（2026-10-22 用户口径「细线要刚好两两连着每一段残影」）：\n" +
             "开 = 细线只由 PlayerUltimateSkill 在每段穿斩结束时按「前一张残影锚点 → 本段落点」精确生成，" +
             "下面的速度/角度启发式**不再生成细线**（它会把一段画成两三道、还会往两端多长 1.2m，所以观感是「胡乱出现」）；\n" +
             "关 = 回到旧的启发式（速度闸 + 方向突变 + 定时切段）")]
    [SerializeField] private bool ghostPairTrajectory = true;
    [Tooltip("轨迹线端点抬高（米）：残影锚点在脚下，抬到躯干高度才像「连着两张残影」")]
    [SerializeField] private float trajectoryLift = 1f;
    [Tooltip("轨迹线两端额外延长（米）：0 = 严格端点对端点（残影↔残影）；>0 会让线探出残影，旧启发式是 1.2")]
    [SerializeField] private float trajectoryExtend = 0f;
    [Tooltip("细线颜色（白；与大招蓝色残影区分）。Alpha 由淡出协程按寿命衰减，起始值越接近 1 越实")]
    [SerializeField] private Color dashLineColor = new Color(1f, 1f, 1f, 1f);
    [Tooltip("细线宽度（米）：0.026 = 原 0.02 的 1.3 倍（2026-10-18 用户：太细，+30%）")]
    [SerializeField] private float dashLineWidth = 0.026f;
    [Tooltip("兜底时间分段（秒）：方向突变检测为主，方向变化不明显时按这个间隔切段（略大于单段穿越 0.225s，避免一段画成两道线）")]
    [SerializeField] private float dashSegmentTime = 0.3f;
    [Tooltip("细线完全消散的时长（秒，真实时间）")]
    [SerializeField] private float dashLineFade = 0.9f;
    [Tooltip("触发细线的最小位移速度（米/秒）：蓄力/定格速度不足时不画线")]
    [SerializeField] private float dashMinSpeed = 5f;
    [Tooltip("一段位移的最短长度（米）：太短不画线（避免碎点）")]
    [SerializeField] private float dashMinLength = 0.6f;
    [Tooltip("细线两端各向外延长的长度（米）：让线比实际位移更长、更像刀光（2026-10-18 用户：拉长线）。0 = 只画位移本身")]
    [SerializeField] private float dashLineExtend = 1.2f;
    [Tooltip("位移速度超过此值判定为瞬移（传送/钉位），不画线并清空拖尾。用速度而不是单帧位移，低帧率下才不会把高速冲刺误判成瞬移")]
    [SerializeField] private float teleportSpeed = 80f;
    [Tooltip("位移方向突变超过此角度（度）就认为「上一段位移结束、下一段开始」⇒ 收线起新段。乱舞每段穿越方向都大幅变化，所以这是「每次位移一道线」的主判据")]
    [SerializeField] private float dashAngleChange = 12f;

    [Header("② 位移拖尾（跟随本体）")]
    [Tooltip("总开关：本体是否带一根细拖尾")]
    [SerializeField] private bool dashTrail = true;
    [Tooltip("拖尾宽度（米）")]
    [SerializeField] private float dashTrailWidth = 0.03f;
    [Tooltip("拖尾保留时长（秒）")]
    [SerializeField] private float dashTrailTime = 0.22f;

    // ================================================================ 运行时
    private Volume darkenVolume;
    private VolumeProfile darkenProfile;
    private ColorAdjustments darkenColorAdjust;
    private Vignette darkenVignetteEffect;
    private float darkenWeight;

    private TrailRenderer dashTrailRenderer;
    private Material dashLineMaterial;   // 细线/拖尾共享材质（颜色全走顶点色，1 个大招只 1 个材质）

    private Vector3 lastPos;
    private Vector3 segmentStart;
    private Vector3 segmentDir;
    private float segmentAccum;
    private bool dashInProgress;
    private bool stateInit;
    private bool wasUltActive;
    private bool warnedOnce;

    // ================================================================ 生命周期
    private void Awake()
    {
        if (ultimate == null) ultimate = GetComponent<PlayerUltimateSkill>();
        if (ultimate == null)
            Debug.LogWarning("[PlayerUltimateVFX] 同物体上找不到 PlayerUltimateSkill（大招压暗/细线不会触发）", this);
        if (darkenScene || dashLine || dashTrail)
            dashLineMaterial = CreateUnlitMaterial("Universal Render Pipeline/Particles/Unlit", Color.white, null);
        if (darkenScene) BuildDarkenVolume();
        if (dashTrail) BuildDashTrail();
        lastPos = transform.position;
        segmentStart = lastPos;
    }

    private void OnDestroy()
    {
        if (darkenVolume != null) Destroy(darkenVolume.gameObject);
        if (darkenProfile != null) Destroy(darkenProfile);
        if (dashTrailRenderer != null) Destroy(dashTrailRenderer.gameObject);
        if (dashLineMaterial != null) Destroy(dashLineMaterial);
    }

    private void Update()
    {
        try
        {
            bool active = ultimate != null && ultimate.IsUltimateActive;
            TickDarken(active);
            TickDashLine(active);
            wasUltActive = active;
        }
        catch (System.Exception e)
        {
            if (!warnedOnce)
            {
                warnedOnce = true;
                Debug.LogWarning("[PlayerUltimateVFX] 大招特效更新失败（已忽略，不影响演出）：" + e.Message, this);
            }
        }
    }

    // ================================================================ ① 压暗
    /// <summary>建一次性 Global Volume（优先级高于场景里的 Global Volume，权重从 0 淡入）。</summary>
    private void BuildDarkenVolume()
    {
        try
        {
            GameObject go = new GameObject("UltimateDarkenVolume");
            go.transform.SetParent(transform, false);

            darkenProfile = ScriptableObject.CreateInstance<VolumeProfile>();

            darkenColorAdjust = darkenProfile.Add<ColorAdjustments>(true);
            darkenColorAdjust.postExposure.overrideState = true;
            darkenColorAdjust.postExposure.value = darkenPostExposure;
            darkenColorAdjust.saturation.overrideState = true;
            darkenColorAdjust.saturation.value = darkenSaturation;
            darkenColorAdjust.contrast.overrideState = true;
            darkenColorAdjust.contrast.value = darkenContrast;
            darkenColorAdjust.colorFilter.overrideState = true;
            darkenColorAdjust.colorFilter.value = darkenColorFilter;

            darkenVignetteEffect = darkenProfile.Add<Vignette>(true);
            darkenVignetteEffect.intensity.overrideState = true;
            darkenVignetteEffect.intensity.value = darkenVignette;
            darkenVignetteEffect.smoothness.overrideState = true;
            darkenVignetteEffect.smoothness.value = 0.45f;

            darkenVolume = go.AddComponent<Volume>();
            darkenVolume.isGlobal = true;
            darkenVolume.priority = 50f;   // 场景 Global Volume 默认 0：保证本 Volume 叠在上面
            darkenVolume.weight = 0f;
            darkenVolume.sharedProfile = darkenProfile;
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[PlayerUltimateVFX] 压暗 Volume 创建失败（大招将不变黑）：" + e.Message, this);
            darkenVolume = null;
        }
    }

    private void TickDarken(bool ultActive)
    {
        if (darkenVolume == null) return;
        float target = ultActive ? 1f : 0f;
        if (Mathf.Approximately(darkenWeight, target) && Mathf.Approximately(darkenVolume.weight, target)) return;

        float dur = target > darkenWeight ? darkenFadeIn : darkenFadeOut;
        float step = Time.unscaledDeltaTime / Mathf.Max(0.01f, dur);
        darkenWeight = Mathf.MoveTowards(darkenWeight, target, step);
        darkenVolume.weight = darkenWeight;
    }

    // ================================================================ ② 细线
    private void BuildDashTrail()
    {
        try
        {
            GameObject go = new GameObject("UltDashTrail");
            go.transform.SetParent(transform, false);

            dashTrailRenderer = go.AddComponent<TrailRenderer>();
            dashTrailRenderer.sharedMaterial = dashLineMaterial;
            dashTrailRenderer.time = dashTrailTime;
            dashTrailRenderer.widthMultiplier = dashTrailWidth;
            dashTrailRenderer.widthCurve = AnimationCurve.Linear(0f, 1f, 1f, 0.25f);
            dashTrailRenderer.minVertexDistance = 0.04f;
            dashTrailRenderer.numCapVertices = 2;
            dashTrailRenderer.numCornerVertices = 2;
            dashTrailRenderer.alignment = LineAlignment.View;
            dashTrailRenderer.textureMode = LineTextureMode.Stretch;
            dashTrailRenderer.shadowCastingMode = ShadowCastingMode.Off;
            dashTrailRenderer.receiveShadows = false;
            dashTrailRenderer.emitting = false;

            Gradient g = new Gradient();
            Color c = dashLineColor;
            g.SetKeys(
                new GradientColorKey[] { new GradientColorKey(c, 0f), new GradientColorKey(c, 1f) },
                new GradientAlphaKey[] {
                    new GradientAlphaKey(0f, 0f),
                    new GradientAlphaKey(c.a, 0.15f),
                    new GradientAlphaKey(0f, 1f) });
            dashTrailRenderer.colorGradient = g;
            dashTrailRenderer.Clear();
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[PlayerUltimateVFX] 位移拖尾创建失败（只保留世界细线）：" + e.Message, this);
            dashTrailRenderer = null;
        }
    }

    private void TickDashLine(bool ultActive)
    {
        Vector3 pos = transform.position;
        float dt = Time.deltaTime;
        Vector3 delta = pos - lastPos; delta.y = 0f;
        float disp = delta.magnitude;
        // 用「速度」判瞬移：单帧位移会随帧率变大，速度不会（低帧率下高速冲刺不会被误判成传送）
        float speed = dt > 0.0001f ? disp / dt : 0f;

        if (!ultActive)
        {
            if (dashInProgress) EndSegment(lastPos);
            if (dashTrailRenderer != null && dashTrailRenderer.emitting) dashTrailRenderer.emitting = false;
            lastPos = pos;
            return;
        }

        // 瞬移（传送/钉位）：不画线，清空拖尾，从新位置重新开始计段
        if (speed > teleportSpeed)
        {
            if (dashTrailRenderer != null) dashTrailRenderer.Clear();
            dashInProgress = false;
            segmentAccum = 0f;
            segmentStart = pos;
            lastPos = pos;
            return;
        }

        bool moving = speed >= dashMinSpeed;
        Vector3 dir = disp > 0.0001f ? delta / disp : segmentDir;

        if (!moving)
        {
            if (dashInProgress) EndSegment(lastPos);
        }
        else
        {
            if (!dashInProgress)
            {
                dashInProgress = true;
                segmentStart = lastPos;
                segmentDir = dir;
                segmentAccum = 0f;
            }
            else if (Vector3.Angle(segmentDir, dir) > dashAngleChange)
            {
                // 位移方向突变 = 上一段位移到点、下一段开始（乱舞每段穿越方向都大幅变化）
                EndSegment(lastPos);
                dashInProgress = true;
                segmentStart = lastPos;
                segmentDir = dir;
                segmentAccum = 0f;
            }

            // 兜底：方向变化不明显时，按固定时间切段（≈单段穿越时长）
            segmentAccum += dt;
            if (segmentAccum >= dashSegmentTime)
            {
                EndSegment(pos);
                dashInProgress = true;
                segmentStart = pos;
                segmentDir = dir;
                segmentAccum = 0f;
            }
        }

        if (dashTrailRenderer != null && dashTrailRenderer.emitting != moving)
            dashTrailRenderer.emitting = moving;

        lastPos = pos;
    }

    /// <summary>收一段位移：长度够就在世界空间留一道细线（淡出后销毁）。</summary>
    private void EndSegment(Vector3 endPos)
    {
        dashInProgress = false;
        segmentAccum = 0f;
        if (!dashLine) return;
        // 残影轨迹模式：细线只由 AddTrajectorySegment 精确生成（启发式会把一段画成好几道/两端多长 1.2m）
        if (ghostPairTrajectory) return;
        float len = FlatDist(segmentStart, endPos);
        if (len < dashMinLength) return;
        SpawnLine(segmentStart, endPos, dashLineExtend);
    }

    // ================================================================ ②' 残影轨迹线（两两相连）
    /// <summary>
    /// 残影轨迹线（2026-10-22 用户口径）：由 <see cref="PlayerUltimateSkill"/> 在每段穿斩**到位后**调用，
    /// 起点 = 上一张残影的锚点（= 本段冲刺起点），终点 = 本段落点（= 下一张残影的锚点）。
    /// ⇒ 每根线严格连接相邻两张残影，线本身就是这段位移的轨迹，不再是「速度超过阈值就随手画一道」。
    /// 终段（落点不留影）与收尾冲刺不画线——那边没有「两张残影」可连。
    /// 任何异常只写警告，不影响大招演出。
    /// </summary>
    public void AddTrajectorySegment(Vector3 from, Vector3 to)
    {
        if (!ghostPairTrajectory || !dashLine) return;
        SpawnLine(from, to, trajectoryExtend);
    }

    private void SpawnLine(Vector3 from, Vector3 to, float extend)
    {
        try
        {
            // 两端各向外延长 extend 米（沿位移方向）；残影轨迹模式默认 0 = 端点严格落在残影锚点上
            if (extend > 0.0001f)
            {
                Vector3 dir = to - from; dir.y = 0f;
                if (dir.sqrMagnitude > 0.0001f)
                {
                    Vector3 ext = dir.normalized * extend;
                    from -= ext;
                    to += ext;
                }
            }

            GameObject go = new GameObject("UltDashLine");
            go.transform.SetParent(null);   // LineRenderer 用自己的世界坐标，不跟随玩家

            // 抬高到躯干高度：残影锚点在脚下，抬起来才像「连着两张残影」。
            // 高度差保留（内圈 0/0.8、外圈 1.6/2.8）——轨迹本来就有起伏，不是一条贴地直线。
            Vector3 lift = Vector3.up * trajectoryLift;

            LineRenderer lr = go.AddComponent<LineRenderer>();
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.SetPosition(0, from + lift);
            lr.SetPosition(1, to + lift);
            lr.startWidth = dashLineWidth;
            lr.endWidth = dashLineWidth * 0.35f;
            lr.numCapVertices = 2;
            lr.numCornerVertices = 2;
            lr.alignment = LineAlignment.View;
            lr.textureMode = LineTextureMode.Stretch;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            lr.sharedMaterial = dashLineMaterial;   // 全部细线共享 1 个材质，颜色/淡出走顶点色
            lr.startColor = dashLineColor;
            lr.endColor = dashLineColor;

            StartCoroutine(FadeLine(lr, dashLineFade));
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[PlayerUltimateVFX] 位移细线生成失败（已忽略）：" + e.Message, this);
        }
    }

    private IEnumerator FadeLine(LineRenderer lr, float life)
    {
        float t = 0f;
        Color baseColor = dashLineColor;
        while (t < life && lr != null)
        {
            t += Time.unscaledDeltaTime;
            float a = Mathf.Clamp01(1f - t / Mathf.Max(0.01f, life));
            Color c = baseColor;
            c.a *= a;
            lr.startColor = c;   // 顶点色：URP Particles/Unlit 按顶点色乘，材质本身不动
            lr.endColor = c;
            yield return null;
        }
        if (lr != null) Destroy(lr.gameObject);
    }

    // ================================================================ 工具
    private static float FlatDist(Vector3 a, Vector3 b)
    {
        Vector3 d = b - a;
        d.y = 0f;
        return d.magnitude;
    }

    /// <summary>建一个带顶点色的 URP 透明无光照材质（细线/拖尾共用）。</summary>
    private static Material CreateUnlitMaterial(string shaderName, Color color, Texture tex)
    {
        Shader sh = Shader.Find(shaderName);
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Unlit");
        if (sh == null) sh = Shader.Find("Sprites/Default");

        Material m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
        if (m.HasProperty("_Color")) m.SetColor("_Color", color);
        if (tex != null)
        {
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", tex);
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", tex);
        }
        if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);          // 1 = Transparent
        if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);              // 0 = Alpha
        if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
        if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
        if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
        if (m.HasProperty("_Cull")) m.SetInt("_Cull", (int)CullMode.Off);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.DisableKeyword("_ALPHATEST_ON");
        m.renderQueue = 3000;
        return m;
    }
}
