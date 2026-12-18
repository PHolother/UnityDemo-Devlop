using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// BOSS 蓄力「爆气」节奏点 —— WYnightDemo
///
/// 用户定义的形态（多轮反馈定型）：
///   **从 BOSS 身体处炸开 → 向外放波扩散 → 向上喷发的气柱；地上那圈只是上方波的「体现形式」**（不是法阵、不是烟）。
///   六轮反馈修正：①颜色用素材原色 ②必须有「柱」③半径 +0.5m ④地面要波纹（**不要法阵/烟**）
///   ⑤柱必须真的是**垂直**的 ⑥地面那团不透明的烟**必须去掉**。
///
/// 三层结构（每次爆气同时放）：
///   · **气柱层**：**程序化生成**的竖直气柱（Cone 朝上 + StretchedBillboard 拉长的上升光条 + Add 材质），
///     位置在 BOSS 脚下往上喷。为什么不用素材包里的 Aura：实测它并不是竖直的柱（用户第六轮："根本不是垂直的柱子"），
///     程序化才能保证轴向、粗细、速度、透明都是我们要的；想换素材可用 pillarPrefab 覆盖。
///   · **身体层**：胸口高度球状炸开、向外扩散（Spell Pack Explosion_Fire）。
///   · **地面层**：只保留**贴地波纹**（Spell_Fire_5 的 Expansive Wave 根系统），
///     关掉 Explosion（那圈是"法阵"）/ Sparks（那团不透明烟）/ Point Light —— 用户第六轮明确要去掉。
///
/// 节奏：固定间隔 burstCount 次短促爆气；第 burstCount 次之后的下一个节拍 = BOSS 挥砍起手。
///   实测 FocusR 蓄力段 = 0.833 + 2.5 = 3.333s ⇒ burstInterval 1.111s → 0 / 1.111 / 2.222s，第 4 拍 3.333s 起手。
///
/// 触发：每帧轮询 Animator 状态（含 IsInTransition 的 next）+ 第一拍无条件发射 + abortGrace 宽限；动画事件 Pulse() 仅冗余。
/// 安全：任何异常只 Debug.LogWarning。零接线（GreatSwordComboEvents.Awake 建出来）。
/// </summary>
public class BossChargeWave : MonoBehaviour
{
    [Header("气柱层（程序化竖直柱）")]
    [Tooltip("可选：用素材包 prefab 当气柱（留空 = 用下面的程序化气柱，推荐——素材包的 Aura 不是竖直的）")]
    [SerializeField] private GameObject pillarPrefab;

    [Tooltip("气柱材质（Resources）。默认 VFX/ChargePillarMat = Spell Pack Glow.mat（Add 混合、透明）")]
    [SerializeField] private string pillarMaterialResource = "VFX/ChargePillarMat";

    [Tooltip("发射球壳中心高度（米，BOSS 根往上）：**0.1 ≈ 脚底**（第十三轮要求：整体下移、从脚底开始，" +
             "与地面环衔接；=1.0 时刺最低只到 1.03m，下方会空一截）")]
    [SerializeField] private float pillarHeight = 0.1f;
    [Tooltip("柱底半径（米）：约等于柱的粗细")]
    [SerializeField] private float pillarRadius = 0.9f;
    [Tooltip("柱的张开角（度）。**0 = 平行柱（默认，推荐）**：粒子全部竖直上行、不外扩，" +
             "正三角锥靠\"尺寸随寿命递减\"形成；>0 会外扩 ⇒ 远处看是**倒**三角锥（第九轮反馈的根因）")]
    [SerializeField] private float pillarConeAngle = 0f;
    [Tooltip("刺的飞行速度（米/秒）：每根刺沿自己的方向射出去")]
    [SerializeField] private float pillarSpeed = 9f;
    [Tooltip("刺的根数（方向数）：从包裹 BOSS 的壳面朝各方向射出多少根 —— **刺猬感就靠它**（默认 18）")]
    [SerializeField] private int pillarSpikes = 18;
    [Tooltip("每根刺的粒子数（一次性 burst）：太密会糊成团，6~10 比较像刺")]
    [SerializeField] private int pillarPerSpike = 6;
    [Tooltip("刺方向的最小极角（度，相对正上方）：30 ≈ 斜上方")]
    [SerializeField] private float pillarPolarMin = 30f;
    [Tooltip("刺方向的最大极角（度，相对正上方）：88 ≈ 接近水平（不会往地下射）")]
    [SerializeField] private float pillarPolarMax = 88f;
    [Tooltip("粒子宽度（米）：**宽度 = 该值**。第九轮＝0.45 的 70% ⇒ 0.315")]
    [SerializeField] private float pillarSize = 0.315f;
    [Tooltip("沿速度方向拉伸倍数：**长度 ≈ 宽度 × 该值**。改宽度时要同比反调，否则粒子被拉长/压扁" +
             "（0.315 × 4.57 ≈ 1.44m，长度与上一版一致）")]
    [SerializeField] private float pillarStretch = 4.57f;
    [Tooltip("每秒发射数：粒子变细后要提密度，柱才连成一片")]
    [SerializeField] private float pillarRate = 160f;
    [Tooltip("气柱存留时长（秒）：粒子快 ⇒ 存活可以短一些")]
    [SerializeField] private float pillarLife = 0.35f;
    [Tooltip("气柱颜色 A（火系暖色）")]
    [SerializeField] private Color pillarColorA = new Color(1f, 0.45f, 0.1f, 1f);
    [Tooltip("气柱颜色 B（高亮芯）")]
    [SerializeField] private Color pillarColorB = new Color(1f, 0.85f, 0.45f, 1f);

    [Header("地面烟雾层（半透明，不挡 BOSS 动作）")]
    [Tooltip("是否在贴地波纹之外再补一层半透明烟雾粒子（第八轮用户要求：地板不能只有贴图）")]
    [SerializeField] private bool groundSmokeEnabled = true;
    [Tooltip("烟雾材质（Resources）。默认 VFX/ChargePillarMat（Glow.mat，Add 发光 ⇒ 与地面波纹同为火橙色、不遮挡角色）；" +
             "想要真实烟雾可换 VFX/ChargeSmokeMat，但那是深色贴图，低透明度下容易发黑（第九轮反馈：烟雾是黑的）")]
    [SerializeField] private string smokeMaterialResource = "VFX/ChargePillarMat";
    [Tooltip("烟雾发射盘半径（米）：默认与地面波纹等半径")]
    [SerializeField] private float smokeRadius = 3.1f;
    [Tooltip("单个烟团大小（米）")]
    [SerializeField] private float smokeSize = 0.49f;   // 第十三轮：再缩到原来的 70%（0.7 → 0.49）
    [Tooltip("每秒发射数")]
    [SerializeField] private float smokeRate = 80f;
    [Tooltip("烟团寿命（秒）")]
    [SerializeField] private float smokeLife = 0.5f;
    [Tooltip("扩散速度（米/秒）：小 = 贴着地面铺开，不挡动作")]
    [SerializeField] private float smokeSpeed = 1.2f;
    [Tooltip("整体透明度（0~1）：太低会几乎看不见（第九轮 0.18 就是这样）⇒ 默认 0.35")]
    [SerializeField] private float smokeAlpha = 0.35f;
    [Tooltip("烟雾颜色（火系暖色；透明度由上面单独控制）")]
    [SerializeField] private Color smokeColor = new Color(1f, 0.6f, 0.3f, 1f);

    [Header("身体层（球状炸开）")]
    [Tooltip("身体层 prefab（留空 = Resources.Load(bodyResource)）")]
    [SerializeField] private GameObject bodyPrefab;
    [Tooltip("身体层路径：VFX/BossChargeBurst_Fire（火，默认）/ _Arcane（紫）/ _Light（白）")]
    [SerializeField] private string bodyResource = "VFX/BossChargeBurst_Fire";
    [Tooltip("炸开中心高度（米，BOSS 根往上）：胸口约 1.2")]
    [SerializeField] private float bodyHeight = 1.2f;
    [Tooltip("身体层尺寸倍率：1 = prefab 原尺寸")]
    [SerializeField] private float bodySizeMul = 0.72f;
    [Tooltip("身体层要关掉的子物体。**默认关掉 Expansive Wave = 删掉 BOSS 中心那层环**（第九轮反馈）")]
    [SerializeField] private string[] bodyDisableChildren = { "Expansive Wave" };

    [Header("地面层（只留贴地波纹）")]
    [Tooltip("地面层 prefab（留空 = Resources.Load(groundResource)）")]
    [SerializeField] private GameObject groundPrefab;
    [Tooltip("地面层路径（Spell_Fire_5 副本：根系统 = 贴地扩散波）")]
    [SerializeField] private string groundResource = "VFX/BossChargeWave";
    [Tooltip("地面层要关掉的子物体。**默认关掉 Explosion(法阵)/Sparks(不透明烟)/Point Light，只留波纹**")]
    [SerializeField] private string[] groundDisableChildren = { "Explosion", "Sparks", "Point Light" };
    [Tooltip("地面波外缘半径（米）：第十二轮要求每拍扩到接近烟雾边缘 ⇒ 4.6（实测该贴图内容铺满整个面片，外缘半径≈此值）")]
    [SerializeField] private float groundRadius = 4.6f;
    [Tooltip("地面波存活时长（秒）：比另两层略长，扩散过程才看得见（否则环刚要扩就到头了）")]
    [SerializeField] private float groundLife = 0.45f;

    [Header("节奏（固定间隔）")]
    [Tooltip("三次爆气的固定间隔（秒）。1.111 = 蓄力段 3.333s ÷ 3 ⇒ 第 4 拍正好是 BOSS 挥砍起手")]
    [SerializeField] private float burstInterval = 1.111f;
    [Tooltip("爆气次数")]
    [SerializeField] private int burstCount = 3;
    [Tooltip("身体层/地面层每次存活时长（秒）")]
    [SerializeField] private float burstLife = 0.25f;
    [Tooltip("中断判定宽限（秒）")]
    [SerializeField] private float abortGrace = 0.35f;

    [Header("颜色")]
    [Tooltip("统一染色：默认关闭（用素材原色）。只对 prefab 层生效，程序化气柱用自己的双色")]
    [SerializeField] private bool useTint = false;
    [SerializeField] private Color tint = new Color(1f, 0.97f, 0.9f, 1f);

    [Header("位置")]
    [SerializeField] private bool snapToGround = true;
    [SerializeField] private float groundProbe = 3f;
    [Tooltip("贴地抬升（米）：第九轮用户要求地面环整体抬高 0.3m ⇒ 0.32")]
    [SerializeField] private float groundLift = 0.32f;
    [SerializeField] private LayerMask groundMask = 1;

    [Header("生命周期")]
    [SerializeField] private bool destroyOnDisable = true;

    [Header("调试")]
    [SerializeField] private bool debugLog = false;

    private static readonly int FocusEnergyIdleHash = Animator.StringToHash("FocusEnergyFromIdleR");
    private static readonly int ChargeStartHash = Animator.StringToHash("FocusR_Start");
    private static readonly int ChargeLoopHash = Animator.StringToHash("FocusR_Loop");

    private readonly List<GameObject> live = new List<GameObject>();
    private Animator animator;
    private Coroutine burstRoutine;
    private bool scheduling;
    private bool wasInCharge;
    private float chargeStartTime = -999f;
    private float lastInChargeTime = -999f;
    private bool abortLogged;
    private Material cachedPillarMaterial;
    private bool warnedPillarMaterial;
    private Material cachedSmokeMaterial;
    private bool warnedSmokeMaterial;

    public static BossChargeWave Ensure(GameObject host)
    {
        if (host == null) return null;
        BossChargeWave w = host.GetComponent<BossChargeWave>();
        if (w == null) w = host.AddComponent<BossChargeWave>();
        return w;
    }

    // ---------------------------------------------------------------- 排程
    private void Update()
    {
        if (animator == null) animator = ResolveAnimator();

        bool inCharge = IsInChargeState();
        if (inCharge)
        {
            lastInChargeTime = Time.time;
            if (!wasInCharge) StartSchedule("轮询检测到蓄力状态");
        }
        else if (scheduling && Time.time - lastInChargeTime > Mathf.Max(abortGrace, 0.05f))
        {
            AbortSchedule("离开蓄力状态 " + (Time.time - lastInChargeTime).ToString("F2") + "s");
        }
        wasInCharge = inCharge;
    }

    private bool IsInChargeState()
    {
        if (animator == null) return false;
        if (IsChargeHash(animator.GetCurrentAnimatorStateInfo(0).shortNameHash)) return true;
        if (animator.IsInTransition(0) && IsChargeHash(animator.GetNextAnimatorStateInfo(0).shortNameHash)) return true;
        return false;
    }

    private static bool IsChargeHash(int h)
    {
        return h == FocusEnergyIdleHash || h == ChargeStartHash || h == ChargeLoopHash;
    }

    public void Pulse()
    {
        if (scheduling) return;
        StartSchedule("动画事件触发");
    }

    /// <summary>
    /// 起跳预告：只生成一次「地面层」特效（focus 蓄力地波的地面圆环 + 贴地烟雾），
    /// 不启动 burst 排程、不生成气柱/身体层。**只贴地**（2026-10-20 用户确认保留地面圆环）。
    /// </summary>
    public void PulseGroundOnce()
    {
        try
        {
            if (animator == null) animator = ResolveAnimator();
            Vector3 groundPos = ResolveGroundPosition();
            // 只在地上：把生成点钉在地面附近（ResolveGroundPosition 已是贴地点，这里再兜一层）
            groundPos.y = Mathf.Max(0.02f, Mathf.Min(groundPos.y, 0.35f));
            SpawnPrefabLayer(groundPrefab, groundResource, groundPos, true, 0);
            SpawnGroundSmoke(groundPos, 0);
            if (debugLog)
            {
                Debug.Log("[BossChargeWave] 单次地面圆环（空中攻击起跳预告）地面@" + groundPos.ToString("F2")
                    + "（半径 " + groundRadius.ToString("F2") + "m）", this);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BossChargeWave] 单次地面圆环失败（已忽略）：" + e.Message, this);
        }
    }

    private void StartSchedule(string why)
    {
        try
        {
            if (animator == null) animator = ResolveAnimator();
            if (burstRoutine != null) StopCoroutine(burstRoutine);
            scheduling = true;
            abortLogged = false;
            chargeStartTime = Time.time;
            burstRoutine = StartCoroutine(BurstRoutine());
            if (debugLog) Debug.Log("[BossChargeWave] 开始排程（" + why + "）t=" + Time.time.ToString("F2"), this);
        }
        catch (Exception e)
        {
            scheduling = false;
            Debug.LogWarning("[BossChargeWave] 爆气排程失败（已忽略）：" + e.Message, this);
        }
    }

    private void AbortSchedule(string why)
    {
        if (burstRoutine != null) { StopCoroutine(burstRoutine); burstRoutine = null; }
        scheduling = false;
        if (debugLog && !abortLogged)
        {
            abortLogged = true;
            Debug.Log("[BossChargeWave] 中止排程（" + why + "）", this);
        }
    }

    private IEnumerator BurstRoutine()
    {
        int n = Mathf.Max(1, burstCount);
        float interval = Mathf.Max(0.05f, burstInterval);
        for (int i = 0; i < n; i++)
        {
            SpawnBurst(i);
            if (i < n - 1) yield return new WaitForSeconds(interval);
        }
        burstRoutine = null;
        scheduling = false;
    }

    public void StopAll()
    {
        if (burstRoutine != null) { StopCoroutine(burstRoutine); burstRoutine = null; }
        scheduling = false;
        for (int i = 0; i < live.Count; i++)
        {
            if (live[i] != null) Destroy(live[i]);
        }
        live.Clear();
    }

    private void OnDisable()
    {
        if (destroyOnDisable) StopAll();
    }

    // ---------------------------------------------------------------- 单次爆气
    private void SpawnBurst(int index)
    {
        Vector3 groundPos = ResolveGroundPosition();
        Vector3 bodyPos = transform.position + Vector3.up * bodyHeight;
        Vector3 pillarPos = transform.position + Vector3.up * pillarHeight;

        SpawnPillar(pillarPos, index);
        SpawnPrefabLayer(bodyPrefab, bodyResource, bodyPos, false, index);
        SpawnPrefabLayer(groundPrefab, groundResource, groundPos, true, index);
        SpawnGroundSmoke(groundPos, index);   // 贴地半透明烟雾（不挡动作）

        if (debugLog)
        {
            Debug.Log(string.Format("[BossChargeWave] 第 {0}/{1} 次爆气 t={2:F3}s（开始后 {3:F3}s）柱@{4} 身体@{5} 地面@{6}（半径 {7:F2}m）",
                index + 1, Mathf.Max(1, burstCount), Time.time, Time.time - chargeStartTime,
                pillarPos.ToString("F2"), bodyPos.ToString("F2"), groundPos.ToString("F2"), groundRadius), this);
        }
    }

    // ---------------------------------------------------------------- 刺猬式爆气（程序化 · 多方向）
    /// <summary>
    /// **刺猬式**：从包裹 BOSS 的一层球壳上，朝 N 个不同方向各射出一根"刺"。
    /// 为什么不用单个粒子系统：Shuriken 的 shape / velocity 语义（SphereShell 的发射方向、VelocityOverLifetime 到底是叠加还是覆盖）
    /// 实测不直观 —— 第九~十一轮反复做出"一条线 / 一个平面"。现在改成**每根刺一个发射器**，
    /// 方向由代码显式给出（Quaternion.LookRotation(dir) ⇒ 本地 +Z 就是刺的方向），因此
    /// "从 BOSS 周围、像刺猬一样朝各个方向扎出去"完全可预期、可调。
    /// </summary>
    private void SpawnPillar(Vector3 center, int index)
    {
        try
        {
            if (pillarPrefab != null) { SpawnPrefabLayer(pillarPrefab, null, center, false, index); return; }

            int n = Mathf.Clamp(pillarSpikes, 1, 64);
            float shell = Mathf.Max(0.05f, pillarRadius);
            for (int i = 0; i < n; i++)
            {
                // 方位角：黄金角错开（避免规律感）；极角：三档交替（保证上下都有刺）
                float azimuth = (i * 137.508f + index * 23f) * Mathf.Deg2Rad;
                float t = (i % 3) * 0.5f;
                float polar = Mathf.Lerp(pillarPolarMin, pillarPolarMax, t) * Mathf.Deg2Rad;
                Vector3 dir = new Vector3(
                    Mathf.Sin(polar) * Mathf.Cos(azimuth),
                    Mathf.Cos(polar),
                    Mathf.Sin(polar) * Mathf.Sin(azimuth)).normalized;
                SpawnSpike(center + dir * shell, dir, index, i);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BossChargeWave] 刺猬爆气生成失败（已忽略）：" + e.Message, this);
        }
    }

    /// <summary>单根刺：一个小发射器，朝向 dir，沿本地 +Z 一次性喷出若干粒子（Stretch 沿速度拉成刺状）。</summary>
    private void SpawnSpike(Vector3 pos, Vector3 dir, int index, int slot)
    {
        GameObject go = new GameObject("BossChargeSpike" + index + "_" + slot);
        go.transform.position = pos;
        go.transform.rotation = Quaternion.LookRotation(dir, Vector3.up);   // 本地 +Z 对准刺的方向

        ParticleSystem ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

        ParticleSystem.MainModule main = ps.main;
        main.duration = 0.15f;
        main.loop = false;
        main.startLifetime = new ParticleSystem.MinMaxCurve(pillarLife * 0.8f, pillarLife);
        main.startSpeed = new ParticleSystem.MinMaxCurve(pillarSpeed * 0.85f, pillarSpeed * 1.15f);
        main.startSize = new ParticleSystem.MinMaxCurve(pillarSize * 0.7f, pillarSize);
        main.startColor = new ParticleSystem.MinMaxGradient(pillarColorA, pillarColorB);
        main.gravityModifier = 0f;
        main.simulationSpace = ParticleSystemSimulationSpace.World;  // 沿发射方向直飞
        main.maxParticles = 64;

        ParticleSystem.EmissionModule em = ps.emission;
        em.rateOverTime = 0f;
        em.SetBursts(new ParticleSystem.Burst[] {
            new ParticleSystem.Burst(0f, (short)Mathf.Clamp(pillarPerSpike, 1, 32)) });

        ParticleSystem.ShapeModule sh = ps.shape;
        sh.enabled = true;
        sh.shapeType = ParticleSystemShapeType.Cone;
        sh.angle = Mathf.Clamp(pillarConeAngle, 0f, 30f);   // 小角度 ⇒ 一根细刺
        sh.radius = 0.04f;
        sh.radiusThickness = 1f;
        sh.rotation = Vector3.zero;                         // 沿本地 +Z 发射

        ParticleSystem.SizeOverLifetimeModule sol = ps.sizeOverLifetime;
        sol.enabled = true;
        sol.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 1f, 1f, 0.35f));

        ParticleSystem.ColorOverLifetimeModule col = ps.colorOverLifetime;
        col.enabled = true;
        Gradient g = new Gradient();
        g.SetKeys(
            new GradientColorKey[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
            new GradientAlphaKey[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.15f), new GradientAlphaKey(0f, 1f) });
        col.color = new ParticleSystem.MinMaxGradient(g);

        ParticleSystemRenderer rd = ps.GetComponent<ParticleSystemRenderer>();
        rd.renderMode = ParticleSystemRenderMode.Stretch;  // 枚举名是 Stretch（CS0117 踩过）
        rd.lengthScale = Mathf.Max(0.1f, pillarStretch);   // 长度 ≈ 宽度 × lengthScale ⇒ 刺
        rd.velocityScale = 0f;
        rd.material = ResolvePillarMaterial();

        ps.Play();
        live.Add(go);
        Destroy(go, pillarLife + 0.8f);
    }

    // ---------------------------------------------------------------- 地面烟雾（半透明）
    /// <summary>
    /// 贴地半透明烟团：圆盘发射（法线朝上，rotX=-90）+ 极低速 + Alpha 混合的 Smoke.mat ⇒ 贴着地面铺开、不遮挡 BOSS 动作。
    /// 与气柱/身体层分离，保证「透明度要高」这点可以单独用 smokeAlpha 调。
    /// </summary>
    private void SpawnGroundSmoke(Vector3 pos, int index)
    {
        if (!groundSmokeEnabled) return;
        try
        {
            GameObject go = new GameObject("BossChargeSmoke" + index);
            go.transform.position = pos;
            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            ParticleSystem.MainModule main = ps.main;
            main.duration = Mathf.Max(0.2f, smokeLife);
            main.loop = false;
            main.startLifetime = new ParticleSystem.MinMaxCurve(smokeLife * 0.6f, smokeLife);
            main.startSpeed = new ParticleSystem.MinMaxCurve(smokeSpeed * 0.6f, smokeSpeed * 1.4f);
            main.startSize = new ParticleSystem.MinMaxCurve(smokeSize * 0.7f, smokeSize);
            float a = Mathf.Clamp01(smokeAlpha);
            main.startColor = new ParticleSystem.MinMaxGradient(
                new Color(smokeColor.r, smokeColor.g, smokeColor.b, a),
                new Color(Mathf.Min(1f, smokeColor.r * 1.2f), Mathf.Min(1f, smokeColor.g * 1.1f), smokeColor.b, a));
            main.gravityModifier = 0f;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 400;

            ParticleSystem.EmissionModule em = ps.emission;
            em.rateOverTime = Mathf.Max(1f, smokeRate);

            ParticleSystem.ShapeModule sh = ps.shape;
            sh.enabled = true;
            sh.shapeType = ParticleSystemShapeType.Circle;   // 圆盘
            sh.radius = Mathf.Max(0.1f, smokeRadius);
            sh.radiusThickness = 1f;                          // 面发射（铺满圆盘）
            sh.rotation = new Vector3(-90f, 0f, 0f);          // 盘面水平、法线朝上

            ParticleSystem.SizeOverLifetimeModule sol = ps.sizeOverLifetime;
            sol.enabled = true;
            sol.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, 0.6f, 1f, 1.3f));

            ParticleSystem.ColorOverLifetimeModule col = ps.colorOverLifetime;
            col.enabled = true;
            Gradient g = new Gradient();
            g.SetKeys(
                new GradientColorKey[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new GradientAlphaKey[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.25f), new GradientAlphaKey(0f, 1f) });
            col.color = new ParticleSystem.MinMaxGradient(g);

            ParticleSystemRenderer rd = ps.GetComponent<ParticleSystemRenderer>();
            rd.renderMode = ParticleSystemRenderMode.Billboard;
            rd.material = ResolveSmokeMaterial();
            rd.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rd.receiveShadows = false;

            ps.Play();
            live.Add(go);
            Destroy(go, smokeLife + 0.8f);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BossChargeWave] 地面烟雾生成失败（已忽略）：" + e.Message, this);
        }
    }

    private Material ResolveSmokeMaterial()
    {
        if (cachedSmokeMaterial != null) return cachedSmokeMaterial;
        cachedSmokeMaterial = Resources.Load<Material>(smokeMaterialResource);
        if (cachedSmokeMaterial == null)
        {
            if (!warnedSmokeMaterial)
            {
                warnedSmokeMaterial = true;
                Debug.LogWarning("[BossChargeWave] 没找到烟雾材质（" + smokeMaterialResource + "），退回气柱材质。", this);
            }
            cachedSmokeMaterial = ResolvePillarMaterial();
        }
        return cachedSmokeMaterial;
    }

    private Material ResolvePillarMaterial()
    {
        if (cachedPillarMaterial != null) return cachedPillarMaterial;

        cachedPillarMaterial = Resources.Load<Material>(pillarMaterialResource);
        if (cachedPillarMaterial == null)
        {
            Shader s = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (s == null) s = Shader.Find("Particles/Standard Unlit");
            if (s == null) s = Shader.Find("Sprites/Default");
            if (s != null) cachedPillarMaterial = new Material(s);
            if (!warnedPillarMaterial)
            {
                warnedPillarMaterial = true;
                Debug.LogWarning("[BossChargeWave] 没找到气柱材质（" + pillarMaterialResource + "），已退回内置粒子材质。", this);
            }
        }
        return cachedPillarMaterial;
    }

    // ---------------------------------------------------------------- prefab 层
    private void SpawnPrefabLayer(GameObject prefabRef, string resource, Vector3 pos, bool isGround, int index)
    {
        try
        {
            GameObject prefab = prefabRef != null ? prefabRef : (string.IsNullOrEmpty(resource) ? null : Resources.Load<GameObject>(resource));
            if (prefab == null)
            {
                if (!string.IsNullOrEmpty(resource)) Debug.LogWarning("[BossChargeWave] 找不到预制体（" + resource + "）", this);
                return;
            }

            GameObject go = Instantiate(prefab, pos, Quaternion.identity, null);
            go.name = "BossChargeWave(" + (isGround ? "Ground" : "Body") + index + ")";
            DisableByName(go, isGround ? groundDisableChildren : bodyDisableChildren);
            ConfigureSystems(go, isGround);

            Destroy(go, (isGround ? Mathf.Max(0.05f, groundLife) : Mathf.Max(0.05f, burstLife)) + 0.6f);
            live.Add(go);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[BossChargeWave] 爆气层生成失败（已忽略）：" + e.Message, this);
        }
    }

    private void DisableByName(GameObject go, string[] names)
    {
        if (names == null || names.Length == 0) return;
        Transform[] all = go.GetComponentsInChildren<Transform>(true);
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i] == null || all[i] == go.transform) continue;
            for (int k = 0; k < names.Length; k++)
            {
                if (!string.IsNullOrEmpty(names[k]) && all[i].name == names[k])
                {
                    all[i].gameObject.SetActive(false);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 覆写：非循环 + 短寿命 + 尺寸。
    /// ⚠ **地面层的"绝对外缘半径"只给根系统**（根 = 贴地波）；其余系统按 prefab 相对比例 × sizeScale，
    ///   否则整层所有系统都被放到 groundRadius 那么大 —— 这就是第六轮"地上的烟变得把 BOSS 全盖住"的根因。
    /// </summary>
    private void ConfigureSystems(GameObject go, bool isGround)
    {
        float life = Mathf.Max(0.05f, isGround ? groundLife : burstLife);
        ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>(true);
        for (int i = 0; i < systems.Length; i++)
        {
            ParticleSystem ps = systems[i];
            if (ps == null || !ps.gameObject.activeInHierarchy) continue;

            ParticleSystem.MainModule main = ps.main;
            float prefabSize = PrefabSizeOf(main);

            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

            main.loop = false;
            main.startLifetime = new ParticleSystem.MinMaxCurve(life);

            bool isRoot = ps.gameObject == go;
            float target;
            if (isGround && isRoot) target = Mathf.Max(0.1f, groundRadius * 2f);   // 只有贴地波按半径定尺寸
            else target = Mathf.Max(0.01f, prefabSize * (isGround ? 1f : bodySizeMul));

            main.startSize = new ParticleSystem.MinMaxCurve(target);
            if (useTint) main.startColor = new ParticleSystem.MinMaxGradient(tint);

            ps.Play();
        }
    }

    private static float PrefabSizeOf(ParticleSystem.MainModule main)
    {
        ParticleSystem.MinMaxCurve c = main.startSize;
        if (c.mode == ParticleSystemCurveMode.TwoConstants) return (c.constantMin + c.constantMax) * 0.5f;
        if (c.mode == ParticleSystemCurveMode.TwoCurves) return (c.curveMin.Evaluate(0.5f) + c.curveMax.Evaluate(0.5f)) * 0.5f;
        return c.constant;
    }

    private Animator ResolveAnimator()
    {
        Animator a = GetComponent<Animator>();
        if (a == null) a = GetComponentInChildren<Animator>(true);
        if (a == null)
        {
            Transform root = transform.root;
            if (root != null && root != transform) a = root.GetComponentInChildren<Animator>(true);
        }
        if (a == null) Debug.LogWarning("[BossChargeWave] 找不到 Animator，蓄力爆气不会触发。", this);
        return a;
    }

    private Vector3 ResolveGroundPosition()
    {
        Vector3 p = transform.position;
        if (!snapToGround) return p + Vector3.up * groundLift;

        RaycastHit hit;
        if (Physics.Raycast(p + Vector3.up * 0.5f, Vector3.down, out hit, groundProbe, groundMask, QueryTriggerInteraction.Ignore))
        {
            p.y = hit.point.y;
        }
        return p + Vector3.up * groundLift;
    }
}
