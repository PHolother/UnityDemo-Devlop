using UnityEngine;
using Script.Base.BattleAttribute;
using Script.Base.Hitbox;

/// <summary>
/// BOSS 空中攻击的飞行刀气（挂在 Assets/Resources/VFX/BossAirBlade.prefab 根）。
///
/// 职责：
///   1. 直线飞行（速度/宽度/伤害由 BossSkills 表 airAttack01/02 的「剑刃速度/剑刃宽度/剑刃伤害」驱动）。
///   2. 命中玩家：走 CombatHandler.HandleHitEx(..., fromBladeWave:true, guardChipDamage) 的统一裁决，
///      与剑刃攻击完全同职责：
///      格挡 → 正常格挡事件（播格挡反应、扣体力、**穿甲伤害照扣**：只出受伤红边、不播受击），刀气消失；
///      招架 → 正常招架事件（不扣血、掉体力、播招架反应）+ 原地镜像锁定飞向 BOSS，
///             命中 BOSS 结算 50 伤害 + 70 失衡；
///      其余 → 正常受击（扣血 + 播受击动画），刀气消失。
///   3. 对地/对墙消失（前向 SphereCast + 向下 Ray）；命中玩家也立刻消失。
///
/// 配置位置：prefab 根（字段均会被 Init 覆盖，Inspector 值只是未调用 Init 时的兜底）。
/// </summary>
public class BossBladeProjectile : MonoBehaviour
{
    [Header("飞行")]
    [Tooltip("飞行速度（米/秒）：由 airAttack01/02 的「剑刃速度」覆盖")]
    [SerializeField] private float speed = 22f;
    [Tooltip("被玩家弹开后的速度倍数（相对来波速度）：3.9 = 原 3 倍 × 1.3（2026-10-22 用户要求再加速 1.3 倍）")]
    [SerializeField] private float reflectedSpeedMultiplier = 3.9f;
    [Tooltip("命中伤害：由 airAttack01/02 的「剑刃伤害」覆盖（默认 20）")]
    [SerializeField] private int damage = 20;
    [Tooltip("格挡穿甲伤害：玩家格挡成功仍要扣的那份血（穿甲攻击）。由 airAttack01/02 的「格挡穿甲伤害」覆盖，默认 7。\n" +
             "结算走 Health.TakeChipDamage：扣血 + 受伤红边，不播受击动画、不进硬直、不打断格挡。0 = 格挡完全免伤。")]
    [SerializeField] private int guardChipDamage = 7;
    [Tooltip("飞行寿命（秒）：超时自动消失（未命中任何东西）。默认 5s 以配合 3m/s 慢速刀气")]
    [SerializeField] private float lifetime = 5.0f;

    [Header("起飞加速段（让连续两发刀气在 BOSS 身边分开）")]
    [Tooltip("起飞阶段的初速（米/秒）：表速度较慢时，先用这个速度冲出 BOSS 身边，再回落到表速度。\n" +
             "0 或小于表速度 = 关闭（始终用表速度）。例：表速度 3 + 起飞 14×0.6s ⇒ 0.72s 后第一发已离开约 10m，\n" +
             "不会再和第二发（视觉直径 7~8m）糊在一起")]
    [SerializeField] private float launchSpeed = 14f;
    [Tooltip("起飞加速持续时长（秒）：从生成时刻起算")]
    [SerializeField] private float launchDuration = 0.6f;

    [Header("对地/对墙检测")]
    [Tooltip("地面/墙 LayerMask：默认 Default（地面、墙都在该层）")]
    [SerializeField] private LayerMask groundMask = 1;
    [Tooltip("向下探地消失高度（米）：刀气飞到这个离地距离即消失")]
    [SerializeField] private float groundClearance = 0.15f;
    [Tooltip("前向 SphereCast 半径（米）：防止高速穿墙/穿地")]
    [SerializeField] private float forwardProbeRadius = 0.25f;

    [Header("招架反弹（第二轮追加）")]
    [Tooltip("反弹后飞行最长时间（秒）：超时按命中结算一次，避免演出漏结算")]
    [SerializeField] private float reflectMaxLifetime = 1.2f;
    [Tooltip("反弹后与 BOSS 距离小于此值即结算（米）")]
    [SerializeField] private float reflectHitRadius = 1.2f;
    [Tooltip("反弹命中 BOSS 的伤害（走 Health.TakeDamage：普通伤害 + 普通削韧）")]
    [SerializeField] private int reflectBossDamage = 40;
    [Tooltip("反弹命中 BOSS 的失衡值（Poise.AddPoiseDamage）")]
    [SerializeField] private float reflectBossPoise = 65f;
    [Tooltip("反弹锁定 BOSS 的瞄准点高度（米）")]
    [SerializeField] private float bossAimHeight = 1.2f;

    [Header("刀气视觉（2026-10-20：两发都是 Slash1 月牙弧，但朝向规则不同）")]
    [Tooltip("剑气视觉：VFX_Arc（Slash1 月牙弧）")]
    [SerializeField] private Transform visualRoot;
    [Tooltip("（旧）竖向波矩形能量墙 VFX_Rect：已改回剑气；只有勾选 verticalUsesRectWall 时才用")]
    [SerializeField] private Transform rectVisual;
    [Tooltip("竖向波是否仍用旧矩形能量墙：false=剑气弧（默认）；true=回滚到矩形墙")]
    [SerializeField] private bool verticalUsesRectWall = false;
    [Tooltip("竖向波长度（米，两端尖距离）。别太长：波心在玩家胸口高度瞄准线上，太长会戳到地面")]
    [SerializeField] private float verticalWaveLength = 2.0f;
    [Tooltip("横向波长度（米，两端尖距离）")]
    [SerializeField] private float horizontalWaveLength = 3.0f;
    [Tooltip("横向波初始滚转（度，绕飞行轴；玩家视角负值=逆时针）")]
    [SerializeField] private float horizontalWaveRollDeg = 0f;
    [Tooltip("横向波「向上翻转」角度（度，绕水平横轴）。0=正对玩家（看到面）；越大越侧、投影越像一条弯弧；90=完全侧看。建议 40~65，别太大")]
    [SerializeField] private float horizontalWaveTiltDeg = 55f;
    [Tooltip("横向波「偏航」角度（度，绕世界竖轴）：>0 让弧的一侧转向玩家 ⇒ 正面看到的是弧边缘（弯弧）而不是整个面。与 tilt 可组合")]
    [SerializeField] private float horizontalWaveYawDeg = 0f;
    [Tooltip("玩家眼里竖向波的宽度（米，= 刀身厚度 arcSlabDepth 的最终观感基准）")]
    [SerializeField] private float bladeVisualLength = 3.4f;
    [Tooltip("横向波：月牙竖向压扁比例（0.62=长轴的 62%，越小越扁、越像一道横着的月牙）")]
    [SerializeField] private float horizontalWaveFlatten = 0.62f;
    [Tooltip("竖向波：月牙沿飞行方向的深度比例（1=原始月牙弯度；越小越像一道直线）")]
    [SerializeField] private float verticalWaveDepthRatio = 1f;
    [Tooltip("竖向波：沿平面法线方向的厚度倍数（刀气薄片的宽度）。1≈0.56m 太细看不清；2.2≈1.2m")]
    [SerializeField] private float verticalWaveThickness = 2.2f;
    [Tooltip("剑气碰撞组（挂在 VFX_Arc 下、随弧一起转 ⇒ 看到哪就打到哪）")]
    [SerializeField] private Transform arcHitboxGroup;
    [Tooltip("剑气命中胶囊半径（网格局部单位；调小=更贴合可见弧、命中更准更晚）")]
    [SerializeField] private float arcHitboxRadius = 0.45f;
    [Tooltip("剑气命中胶囊长度（网格局部单位；0=球形。越大命中体积越厚 ⇒ 越容易「还没碰到视觉面就判定命中」）")]
    [SerializeField] private float arcHitboxThickness = 0.15f;
    [Tooltip("旧矩形墙的碰撞组（根下的竖直薄条）；只有 verticalUsesRectWall 打开时才启用")]
    [SerializeField] private Transform barHitboxGroup;
    [Tooltip("强制剑气整条弧可见：修掉粒子 colorOverLifetime 把揭示量(r 通道)驱动成 0 的问题" +
             "（不修的话飞行后半段整条弧都不可见，但 hitbox 还在 ⇒ 玩家觉得「一团空气打中我」）")]
    [SerializeField] private bool forceFullReveal = true;

    [Header("静态剑气（程序化月牙网格，2026-10-20 六轮）")]
    [Tooltip("true=静态月牙网格（默认：方向与命中体积天然一致）；false=回退到旧粒子弧")]
    [SerializeField] private bool useStaticBladeVisual = true;
    [Tooltip("月牙材质（留空 = Resources/VFX/BossBladeRect 径向发光；也可试 VFX/BossBladeArc 墨绘）")]
    [SerializeField] private Material bladeWaveMaterial;
    [Tooltip("月牙半径（网格单位）：越大越平直")]
    [SerializeField] private float arcRadius = 2.2f;
    [Tooltip("月牙张角（度）：两端尖之间的角度，140~160 约半环，越小越平")]
    [SerializeField] private float arcSpanDeg = 140f;
    [Tooltip("月牙条带厚度（网格单位，径向）：越大越粗")]
    [SerializeField] private float arcBandThickness = 0.8f;
    [Tooltip("横向波弧带宽度补偿：只影响横向波。弧长放大多少倍，就把这里设为 1/倍数 ⇒ 只变长、不变厚（1=不补偿）")]
    [SerializeField] private float horizontalBandThicknessFactor = 1f;

    [Tooltip("月牙实体厚度（网格单位，沿平面法线）。0.35≈0.6m：竖向波正面看到的就是这条厚度 ⇒ 必须 >0，否则正面看是零宽薄片、完全看不见")]
    [SerializeField] private float arcSlabDepth = 0.105f;
    [Tooltip("竖向波颜色（HDR，>1 触发 Bloom）：默认蓝")]
    [SerializeField] private Color verticalWaveColor = new Color(0.35f, 0.65f, 1.8f, 0.9f);
    [Tooltip("横向波颜色（HDR）：默认红")]
    [SerializeField] private Color horizontalWaveColor = new Color(1.6f, 0.25f, 0.12f, 0.9f);
    [Tooltip("被玩家弹开后的颜色（HDR）：默认绿")]
    [SerializeField] private Color reflectedWaveColor = new Color(0.35f, 1.7f, 0.45f, 0.9f);
    [Tooltip("命中球数量（沿月牙等距分布，视觉=命中体积）")]
    [SerializeField] private int arcHitSphereCount = 11;

    // 运行期
    private GameObject attackerRoot;      // 当前归属（未反弹=BOSS 根；反弹后=玩家根）
    private GameObject bossRoot;          // 原始发射者（反弹后的目标）
    private Vector3 direction;
    private HitboxController hitbox;
    private Transform visualMirrorRoot;
    private Transform staticVisual;               // 运行时创建的静态月牙视觉
    private Material runtimeMaterialVertical;      // 竖向波材质（蓝）
    private Material runtimeMaterialHorizontal;    // 横向波材质（红）
    private Material runtimeMaterialVerticalReflected;    // 反弹后的竖向波（绿）
    private Material runtimeMaterialHorizontalReflected;  // 反弹后的横向波（绿）
    private float hitWorldPerLocal = 1f;           // 命中球局部半径 → 世界半径的比例
    private bool materialIsVertical;               // 当前构建中的波型（ResolveBladeWaveMaterial 用）
    private static Mesh cachedArcMeshSlab;        // 实体月牙（竖向波：需要厚度才能正面看见）
    private static Mesh cachedArcMeshFlat;        // 单层薄片月牙（横向波：避免内外两条棱被看成"两个波"）
    private static float cachedArcKey = -1f;
    private float lifeTimer;
    private float flightTimer;
    private float reflectTimer;
    private bool dead;
    private float initSpeed;                       // 生成时的飞行速度（反弹倍数基准）
    private bool reflected;

    /// <summary>是否已被玩家招架反弹：反弹后的波属于玩家攻击，不参与 BOSS 的"同屏单波"限制。</summary>
    public bool IsReflected { get { return reflected; } }
    private bool reflectedApplied;

    /// <summary>初始化（由 BossAirAttackController.FireBlade 调用）。</summary>
    /// <param name="bossRoot">发射者 BOSS 根（反弹后仍用它做目标）</param>
    /// <param name="dir">生成瞬间锁定的飞行方向（之后不再追踪玩家）</param>
    /// <param name="spd">表速度</param>
    /// <param name="width">表宽度（= 根缩放）</param>
    /// <param name="dmg">表伤害</param>
    /// <param name="verticalWave">true=竖向波（刀气弧立起来，正面朝飞行方向）；false=横向波（刀气弧横着）</param>
    /// <param name="chipDmg">格挡穿甲伤害（玩家格挡成功仍扣的血；0=格挡完全免伤）</param>
    public void Init(GameObject bossRoot, Vector3 dir, float spd, float width, int dmg, bool verticalWave, int chipDmg = 7)
    {
        this.bossRoot = bossRoot;
        attackerRoot = bossRoot;
        direction = dir.sqrMagnitude > 0.0001f ? dir.normalized : transform.forward;
        speed = Mathf.Max(0.01f, spd);
        initSpeed = speed;
        EnsureHitRadiusForSpeed(speed);
        damage = dmg;
        guardChipDamage = Mathf.Max(0, chipDmg);
        lifeTimer = 0f;
        flightTimer = 0f;
        dead = false;
        reflected = false;
        reflectedApplied = false;

        // 视觉 + hitbox 一起缩放（宽度来自配表）
        float w = Mathf.Max(0.01f, width);
        transform.localScale = new Vector3(w, w, w);

        Rigidbody rb = GetComponent<Rigidbody>();
        if (rb != null)
        {
            rb.isKinematic = true;
            rb.useGravity = false;
        }

        // ── 视觉 ──
        // 2026-10-20 六轮（用户口径）：刀波改成「静态弹射物」= 程序化月牙网格 + 一张材质。
        // 不再用 Hovl 粒子弧：弧的可见形状被 Paint1 斜笔触主导、且色带/揭示随时间变，方向和 hitbox 都难校准。
        //   · 竖向波：网格平面「包含飞行方向」+ 长轴竖直 ⇒ 玩家正面只看到一条竖波，侧面才是月牙；
        //   · 横向波：网格平面「垂直于飞行方向」+ 长轴水平 ⇒ 玩家正面看到一枚横着的月牙飞来。
        // 网格局部 +Z = 平面法线、+Y = 长轴（两端尖）、+X = 凸面；姿态用世界坐标 LookRotation 一次定死。
        bool useRect = verticalWave && verticalUsesRectWall;
        if (visualRoot == null) visualRoot = transform.Find("VFX_Arc");
        if (rectVisual == null) rectVisual = transform.Find("VFX_Rect");
        if (arcHitboxGroup == null) arcHitboxGroup = transform.Find("VFX_Arc/Hitbox_Arc");
        if (barHitboxGroup == null) barHitboxGroup = transform.Find("Hitbox_Bar");

        if (useStaticBladeVisual && !useRect)
        {
            // 旧粒子视觉 / 旧命中组全部关掉：静态视觉自带命中球（视觉 = 命中体积）
            if (visualRoot != null) visualRoot.gameObject.SetActive(false);
            if (rectVisual != null) rectVisual.gameObject.SetActive(false);
            if (arcHitboxGroup != null) arcHitboxGroup.gameObject.SetActive(false);
            if (barHitboxGroup != null) barHitboxGroup.gameObject.SetActive(false);
            BuildStaticBladeVisual(verticalWave, w);
            visualMirrorRoot = staticVisual;
        }
        else
        {
            // ── 回退路径：旧粒子弧 / 旧矩形墙 ──
            Transform waveVisual = useRect ? rectVisual : visualRoot;
            Transform unusedVisual = useRect ? visualRoot : rectVisual;
            if (unusedVisual != null) unusedVisual.gameObject.SetActive(false);

            if (waveVisual != null)
            {
                waveVisual.gameObject.SetActive(true);
                if (useRect)
                {
                    waveVisual.localRotation = Quaternion.identity;
                    waveVisual.localScale = Vector3.one;
                }
                else
                {
                    float meshLong = 4.322f;
                    ParticleSystemRenderer arcRenderer = waveVisual.GetComponent<ParticleSystemRenderer>();
                    if (arcRenderer != null && arcRenderer.mesh != null && arcRenderer.mesh.bounds.size.y > 0.001f)
                        meshLong = arcRenderer.mesh.bounds.size.y;
                    float k = Mathf.Max(0.01f, bladeVisualLength) / (meshLong * w);

                    Vector3 planeNormal;
                    Vector3 tipsAxis;
                    if (verticalWave)
                    {
                        planeNormal = Vector3.Cross(direction, Vector3.up);
                        if (planeNormal.sqrMagnitude < 0.0001f) planeNormal = Vector3.Cross(transform.forward, Vector3.up);
                        planeNormal.Normalize();
                        tipsAxis = Vector3.ProjectOnPlane(Vector3.up, planeNormal);
                    }
                    else
                    {
                        planeNormal = -direction;
                        tipsAxis = Vector3.Cross(planeNormal, Vector3.up);
                    }
                    if (tipsAxis.sqrMagnitude < 0.0001f) tipsAxis = Vector3.up;
                    waveVisual.rotation = Quaternion.LookRotation(planeNormal, tipsAxis.normalized);
                    waveVisual.localScale = verticalWave
                        ? new Vector3(k * Mathf.Max(0.05f, verticalWaveDepthRatio), k, Mathf.Max(0.1f, verticalWaveThickness))
                        : new Vector3(k * Mathf.Clamp01(horizontalWaveFlatten), k, 1f);
                    if (forceFullReveal) ForceFullParticleReveal(waveVisual);
                }
            }
            visualMirrorRoot = waveVisual;

            if (arcHitboxGroup != null) arcHitboxGroup.gameObject.SetActive(!useRect);
            if (barHitboxGroup != null) barHitboxGroup.gameObject.SetActive(useRect);
            if (!useRect && arcHitboxGroup != null)
            {
                CapsuleCollider[] caps = arcHitboxGroup.GetComponentsInChildren<CapsuleCollider>(true);
                for (int i = 0; i < caps.Length; i++)
                {
                    if (caps[i] == null) continue;
                    caps[i].radius = Mathf.Max(0.01f, arcHitboxRadius);
                    caps[i].height = Mathf.Max(0f, arcHitboxThickness);
                }
            }
        }

        hitbox = GetComponent<HitboxController>();
        if (hitbox != null)
        {
            hitbox.attacker = bossRoot;
            hitbox.OnHitAtPoint -= OnBladeHit;   // 幂等：重复 Init 不重复订阅
            hitbox.OnHitAtPoint += OnBladeHit;
            hitbox.EnableHitbox();               // 清 hitTargets + 重查 BattleAttributes（attacker 根下必须有 BattleAttributes）
        }

        ParticleSystem[] systems = GetComponentsInChildren<ParticleSystem>(true);
        for (int i = 0; i < systems.Length; i++)
        {
            if (systems[i] != null) systems[i].Play();
        }
    }

    /// <summary>
    /// 修「刀气只看得见一小段、其余透明但照样打中玩家」：
    /// Wipe 材质的弧长揭示量 = <c>_RevealFrac × 粒子顶点色 r</c>，而 Hovl 原 prefab 的
    /// <c>colorOverLifetime</c> 是给它自己 0.3s 寿命设计的（r：0.22 处 1 → 0.65 处 0，alpha 1→0）。
    /// 刀气寿命被拉到 5s 后 ⇒ 出生 3.25s 之后 r=0，整条弧完全不可见，可 <c>Hitbox_Arc</c> 仍然覆盖整条弧，
    /// 于是玩家看到"一团空气飞过去却打中我"。这里把顶点色强制成白色（r=1）⇒ 整条弧全程可见，
    /// 视觉与命中体积一致；只在寿命末 20% 淡出（正常都会被命中/落地提前销毁）。
    /// </summary>
    /// <summary>
    /// 生成/复用「静态月牙」视觉：程序化网格 + 单张材质，并按波型摆好世界姿态。
    /// 网格约定：局部 +Z = 平面法线，+Y = 长轴（两端尖），+X = 凸面（弧顶）。
    ///   · 竖向波：平面含飞行方向 + 长轴竖直（正面一条竖波 / 侧面月牙）
    ///   · 横向波：平面 ⟂ 飞行方向 + 长轴水平（正面一枚横着的月牙）
    /// </summary>
    /// <summary>
    /// 静态剑气材质：运行时创建 URP Unlit 透明（加色）材质。
    /// 不用 Hovl 粒子 shader —— 粒子 shader 依赖粒子顶点流，放到普通 MeshRenderer 上不渲染。
    /// </summary>
    /// <summary>按速度放大命中球半径：高速波在 0.02s 物理步内位移可能超过球半径而"穿过"玩家。</summary>
    private void EnsureHitRadiusForSpeed(float spd)
    {
        if (staticVisual == null) return;
        Transform hitArc = staticVisual.Find("Hit_Arc");
        if (hitArc == null) return;
        float stepWorld = Mathf.Abs(spd) * Time.fixedDeltaTime;
        float needWorld = stepWorld * 0.6f;                    // 需要的最小世界半径（保证相邻步重叠）
        float needLocal = needWorld / Mathf.Max(0.01f, hitWorldPerLocal);
        for (int i = 0; i < hitArc.childCount; i++)
        {
            Transform s = hitArc.GetChild(i);
            SphereCollider sc = s != null ? s.GetComponent<SphereCollider>() : null;
            if (sc == null) continue;
            sc.radius = Mathf.Max(sc.radius, needLocal);
        }
    }

    /// <summary>反弹后换成绿色材质（反射成功时调用）。</summary>
    private void ApplyReflectedVisualColor()
    {
        if (staticVisual == null) return;
        MeshRenderer mr = staticVisual.GetComponent<MeshRenderer>();
        if (mr == null) return;
        mr.sharedMaterial = ResolveBladeWaveMaterialFor(materialIsVertical, true);
    }

    private Material ResolveBladeWaveMaterial()
    {
        return ResolveBladeWaveMaterialFor(materialIsVertical, false);
    }

    private Material ResolveBladeWaveMaterialFor(bool vertical, bool reflected)
    {
        if (bladeWaveMaterial != null) return bladeWaveMaterial;
        if (vertical && !reflected && runtimeMaterialVertical != null) return runtimeMaterialVertical;
        if (!vertical && !reflected && runtimeMaterialHorizontal != null) return runtimeMaterialHorizontal;
        if (vertical && reflected && runtimeMaterialVerticalReflected != null) return runtimeMaterialVerticalReflected;
        if (!vertical && reflected && runtimeMaterialHorizontalReflected != null) return runtimeMaterialHorizontalReflected;
        if (bladeWaveMaterial != null) return bladeWaveMaterial;


        Shader sh = Shader.Find("Universal Render Pipeline/Unlit");
        if (sh == null) sh = Shader.Find("Sprites/Default");
        if (sh == null) return null;
        Material m = new Material(sh);
        m.name = "BossBladeWave_Runtime";

        Color c = reflected
            ? reflectedWaveColor
            : (vertical ? verticalWaveColor : horizontalWaveColor);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Surface")) m.SetFloat("_Surface", 1f);       // Transparent
        if (m.HasProperty("_Blend")) m.SetFloat("_Blend", 0f);
        if (m.HasProperty("_SrcBlend")) m.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
        if (m.HasProperty("_DstBlend")) m.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);   // 加色
        if (m.HasProperty("_ZWrite")) m.SetFloat("_ZWrite", 0f);
        if (m.HasProperty("_Cull")) m.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
        m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
        m.DisableKeyword("_ALPHAPREMULTIPLY_ON");
        m.SetOverrideTag("RenderType", "Transparent");
        m.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
        // 亮心 + 描边贴图（贴图 u=跨刀身厚度/径向，v=沿弧）：中间亮心、两侧亮边描边、尖端收暗
        Texture2D tex = BuildBladeGradientTexture();
        if (tex != null)
        {
            if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", tex);
            if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", tex);
            m.mainTexture = tex;
        }

        if (vertical) { if (reflected) runtimeMaterialVerticalReflected = m; else runtimeMaterialVertical = m; }
        else { if (reflected) runtimeMaterialHorizontalReflected = m; else runtimeMaterialHorizontal = m; }
        return m;
    }

    /// <summary>程序化「亮心 + 描边」贴图：u 横跨刀身（0=内缘 1=外缘），v 沿弧。
    /// 中心亮心（exp 衰减）+ 两侧描边（窄带高亮）+ 两端尖端压暗。</summary>
    private Texture2D BuildBladeGradientTexture()
    {
        const int W = 64, H = 64;
        Texture2D t = new Texture2D(W, H, TextureFormat.RGBA32, false);
        t.name = "BossBladeWave_Gradient";
        t.wrapMode = TextureWrapMode.Clamp;
        Color[] px = new Color[W * H];
        for (int y = 0; y < H; y++)
        {
            float v = H <= 1 ? 0.5f : (float)y / (H - 1);
            float taperV = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(Mathf.PI * Mathf.Clamp01(v))), 0.35f); // 两端尖更暗
            for (int x = 0; x < W; x++)
            {
                float u = W <= 1 ? 0.5f : (float)x / (W - 1);
                // 实心弧带 + 边缘微亮：中间不能留空，否则薄片会只剩"内外两条棱"看起来像两个波
                float core = Mathf.Exp(-Mathf.Pow((u - 0.5f) / 0.34f, 2f));                 // 主体（宽）
                float edge = Mathf.Abs(u - 0.5f) * 2f;                                     // 0 中心 → 1 边缘
                float rim = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((edge - 0.72f) / 0.28f)); // 边缘微亮
                float a = Mathf.Clamp01(0.92f * core + 0.55f * rim) * Mathf.Clamp01(0.45f + 0.55f * taperV);
                float b = Mathf.Clamp01(0.95f * core + 0.75f * rim);
                px[y * W + x] = new Color(b, b, b, a);
            }
        }
        t.SetPixels(px);
        t.Apply(false, false);
        return t;
    }

    private void BuildStaticBladeVisual(bool verticalWave, float width)
    {
        if (staticVisual == null) staticVisual = transform.Find("VFX_BladeArc");
        if (staticVisual == null)
        {
            GameObject go = new GameObject("VFX_BladeArc");
            go.layer = gameObject.layer;
            go.transform.SetParent(transform, false);
            MeshFilter mf = go.AddComponent<MeshFilter>();
            float bandW = verticalWave ? arcBandThickness : Mathf.Max(0.02f, arcBandThickness * Mathf.Max(0.05f, horizontalBandThicknessFactor));
            mf.sharedMesh = GetArcMesh(false, bandW);   // 两种波都用实体月牙（横向波 tilt 大时需要厚度）
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            materialIsVertical = verticalWave;
            mr.sharedMaterial = ResolveBladeWaveMaterial();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            staticVisual = go.transform;
        }
        staticVisual.gameObject.SetActive(true);

        // 命中球：沿同一月牙等距生成 ⇒ 视觉与命中体积严格同源
        float bandHit = verticalWave ? arcBandThickness : Mathf.Max(0.02f, arcBandThickness * Mathf.Max(0.05f, horizontalBandThicknessFactor));
        BuildStaticHitChain(bandHit);

        // 尺寸：两端尖的距离 = bladeVisualLength（根节点 width 还会再乘一次）
        float half = Mathf.Clamp(arcSpanDeg, 5f, 350f) * 0.5f * Mathf.Deg2Rad;
        float tip2tip = 2f * Mathf.Max(0.01f, arcRadius) * Mathf.Sin(half);
        float wantLen = verticalWave ? verticalWaveLength : horizontalWaveLength;
        float k = Mathf.Max(0.01f, wantLen) / Mathf.Max(0.0001f, tip2tip * Mathf.Max(0.01f, width));
        staticVisual.localScale = new Vector3(k, k, 1f);
        hitWorldPerLocal = Mathf.Max(0.01f, k * Mathf.Max(0.01f, width));

        // 姿态：世界坐标一次定死（不用局部欧拉角，避免被根节点俯角带歪）
        Vector3 planeNormal;
        Vector3 tipsAxis;
        if (verticalWave)
        {
            planeNormal = Vector3.Cross(direction, Vector3.up);          // 水平且 ⟂ 飞行方向 ⇒ 平面含飞行方向
            if (planeNormal.sqrMagnitude < 0.0001f) planeNormal = Vector3.Cross(transform.forward, Vector3.up);
            planeNormal.Normalize();
            tipsAxis = Vector3.ProjectOnPlane(Vector3.up, planeNormal);   // 长轴 = 竖直
        }
        else
        {
            // 横向波：平面 ⟂ 飞行方向（正面朝玩家）；长轴竖直 ⇒ 玩家视角是一枚「)」；凸面（+X）朝屏幕右侧
            planeNormal = -direction;
            tipsAxis = Vector3.ProjectOnPlane(Vector3.up, planeNormal);
        }
        if (tipsAxis.sqrMagnitude < 0.0001f) tipsAxis = Vector3.up;
        Quaternion baseRot = Quaternion.LookRotation(planeNormal, tipsAxis.normalized);
        if (!verticalWave)
        {
            // 玩家视角修正：先绕飞行轴滚转（-90° = 屏幕上逆时针），再绕水平横轴朝 BOSS 侧倾倒
            baseRot = Quaternion.AngleAxis(horizontalWaveRollDeg, planeNormal) * baseRot;
            Vector3 tiltAxis = Vector3.Cross(Vector3.up, direction);
            if (tiltAxis.sqrMagnitude > 0.0001f)
                baseRot = Quaternion.AngleAxis(horizontalWaveTiltDeg, tiltAxis.normalized) * baseRot;   // 俯仰：向上翻转
            if (Mathf.Abs(horizontalWaveYawDeg) > 0.01f)
                baseRot = Quaternion.AngleAxis(horizontalWaveYawDeg, Vector3.up) * baseRot;             // 偏航：弧边缘朝前
        }
        staticVisual.rotation = baseRot;
    }

    /// <summary>沿月牙等距布命中球（挂在静态视觉下，随视觉一起旋转/缩放）。</summary>
    private void BuildStaticHitChain(float bandW)
    {
        if (staticVisual == null) return;
        Transform g = staticVisual.Find("Hit_Arc");
        if (g == null)
        {
            GameObject gg = new GameObject("Hit_Arc");
            gg.layer = gameObject.layer;
            gg.transform.SetParent(staticVisual, false);
            g = gg.transform;
        }

        int n = Mathf.Clamp(arcHitSphereCount, 3, 32);
        float half = Mathf.Clamp(arcSpanDeg, 5f, 350f) * 0.5f * Mathf.Deg2Rad;
        float rBase = Mathf.Max(0.05f, bandW * 0.5f * 1.15f);

        // 补齐节点
        while (g.childCount < n)
        {
            GameObject so = new GameObject("HS" + g.childCount);
            so.layer = gameObject.layer;
            so.transform.SetParent(g, false);
            SphereCollider sc = so.AddComponent<SphereCollider>();
            sc.isTrigger = true;
            so.AddComponent<HitboxPart>();
        }
        for (int i = 0; i < g.childCount; i++)
        {
            Transform so = g.GetChild(i);
            if (so == null) continue;
            if (i >= n) { so.gameObject.SetActive(false); continue; }
            so.gameObject.SetActive(true);
            float t = n <= 1 ? 0.5f : (float)i / (n - 1);
            float ang = -half + 2f * half * t;
            so.localPosition = new Vector3(Mathf.Max(0.01f, arcRadius) * Mathf.Cos(ang), Mathf.Max(0.01f, arcRadius) * Mathf.Sin(ang), 0f);
            so.localRotation = Quaternion.Euler(0f, 0f, ang * Mathf.Rad2Deg - 90f);
            SphereCollider sc2 = so.GetComponent<SphereCollider>();
            float taperH = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(Mathf.PI * Mathf.Clamp01(t))), 0.45f);
            if (sc2 != null) { sc2.isTrigger = true; sc2.radius = Mathf.Max(0.04f, rBase * Mathf.Clamp(taperH, 0.35f, 1f)); }
            if (so.GetComponent<HitboxPart>() == null) so.gameObject.AddComponent<HitboxPart>();
        }
    }

    /// <summary>程序化月牙网格（环带，XY 平面，法线 +Z；uv.x=径向 0内→1外，uv.y=沿弧）。</summary>
    /// <summary>程序化「实体月牙」网格：环带 + 两端收尖 + 沿法线挤出成有厚度的刀身（XY 平面，法线 +Z）。
    /// 竖向波正是靠这个厚度，才能从正面看到"一条波"（薄片侧看宽度为 0 ⇒ 不可见）。
    /// uv.x=跨厚度/径向 0→1，uv.y=沿弧 0→1。</summary>
    private Mesh GetArcMesh(bool flat, float bandW)
    {
        float key = arcRadius * 1000f + arcSpanDeg * 7f + bandW * 31f + arcSlabDepth * 113f + (flat ? 7f : 0f);
        Mesh cached = flat ? cachedArcMeshFlat : cachedArcMeshSlab;
        if (cached != null && Mathf.Abs(cachedArcKey - key) < 0.01f) return cached;

        int seg = 32;
        float half = Mathf.Clamp(arcSpanDeg, 5f, 350f) * 0.5f * Mathf.Deg2Rad;
        float rMid = Mathf.Max(0.05f, arcRadius);
        float band = Mathf.Max(0.02f, bandW);
        float hzBase = Mathf.Max(0.02f, arcSlabDepth) * 0.5f;

        if (flat)
        {
            // 单层薄片：只有一个面（材质双面），不会出现"内外两条棱 = 两个波"
            Vector3[] fvs = new Vector3[(seg + 1) * 2];
            Vector2[] fuvs = new Vector2[(seg + 1) * 2];
            Vector3[] fns = new Vector3[(seg + 1) * 2];
            for (int i = 0; i <= seg; i++)
            {
                float t = (float)i / seg;
                float ang = -half + 2f * half * t;
                float c = Mathf.Cos(ang), sn = Mathf.Sin(ang);
                float taper = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(Mathf.PI * t)), 0.45f);
                float halfBand = Mathf.Max(0.004f, band * 0.5f * taper);
                float rI = Mathf.Max(0.004f, rMid - halfBand);
                float rO = rMid + halfBand;
                fvs[i * 2] = new Vector3(rI * c, rI * sn, 0f);
                fvs[i * 2 + 1] = new Vector3(rO * c, rO * sn, 0f);
                fuvs[i * 2] = new Vector2(0f, t);
                fuvs[i * 2 + 1] = new Vector2(1f, t);
                fns[i * 2] = Vector3.forward;
                fns[i * 2 + 1] = Vector3.forward;
            }
            int[] ftris = new int[seg * 6];
            for (int i = 0; i < seg; i++)
            {
                int a = i * 2, b = i * 2 + 1, c2 = (i + 1) * 2, d = (i + 1) * 2 + 1;
                ftris[i * 6] = a; ftris[i * 6 + 1] = b; ftris[i * 6 + 2] = c2;
                ftris[i * 6 + 3] = b; ftris[i * 6 + 4] = d; ftris[i * 6 + 5] = c2;
            }
            Vector3 fsum = Vector3.zero;
            for (int i = 0; i < fvs.Length; i++) fsum += fvs[i];
            Vector3 favg = fsum / Mathf.Max(1, fvs.Length);
            for (int i = 0; i < fvs.Length; i++) fvs[i] -= favg;
            Mesh fm = new Mesh();
            fm.name = "BladeArc_Flat";
            fm.vertices = fvs; fm.uv = fuvs; fm.normals = fns; fm.triangles = ftris;
            fm.RecalculateBounds();
            cachedArcMeshFlat = fm; cachedArcKey = key;
            return fm;
        }

        // 每个截面 4 个点：内/外 × 前/后
        Vector3[] vs = new Vector3[(seg + 1) * 4];
        Vector2[] uvs = new Vector2[(seg + 1) * 4];
        Vector3[] ns = new Vector3[(seg + 1) * 4];
        for (int i = 0; i <= seg; i++)
        {
            float t = (float)i / seg;
            float ang = -half + 2f * half * t;
            float c = Mathf.Cos(ang), sn = Mathf.Sin(ang);
            // 两端收尖：厚度按 sin(pi*t)^0.45 衰减（两端 0、中间最大）⇒ 真月牙
            float taper = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(Mathf.PI * t)), 0.45f);
            float halfBand = Mathf.Max(0.004f, Mathf.Max(0.01f, bandW) * 0.5f * taper);
            float rI = Mathf.Max(0.004f, rMid - halfBand);
            float rO = rMid + halfBand;
            // 厚度方向也按椭圆轮廓收尖（sin^0.5）：竖向波正面投影 = 两端尖/中间略鼓的椭圆，而不是矩形
            float depthTaper = Mathf.Pow(Mathf.Max(0f, Mathf.Sin(Mathf.PI * t)), 0.5f);
            float hz = Mathf.Max(0.002f, hzBase * depthTaper);
            int o = i * 4;
            vs[o] = new Vector3(rI * c, rI * sn, hz);
            vs[o + 1] = new Vector3(rO * c, rO * sn, hz);
            vs[o + 2] = new Vector3(rO * c, rO * sn, -hz);
            vs[o + 3] = new Vector3(rI * c, rI * sn, -hz);
            uvs[o] = new Vector2(0f, t); uvs[o + 1] = new Vector2(1f, t);
            uvs[o + 2] = new Vector2(1f, t); uvs[o + 3] = new Vector2(0f, t);
            // 法线先给 +Z（URP Unlit 不用光照，法线只用于 bounds/剔除）
            ns[o] = Vector3.forward; ns[o + 1] = Vector3.forward; ns[o + 2] = Vector3.back; ns[o + 3] = Vector3.back;
        }

        int quads = seg * 4 + 2;
        int[] tris = new int[quads * 6];
        int w = 0;
        for (int i = 0; i < seg; i++)
        {
            int a = i * 4, b = (i + 1) * 4;
            // 四个侧面：前(0,1) 外(1,2) 后(2,3) 内(3,0)
            for (int k = 0; k < 4; k++)
            {
                int k2 = (k + 1) % 4;
                tris[w++] = a + k; tris[w++] = a + k2; tris[w++] = b + k;
                tris[w++] = a + k2; tris[w++] = b + k2; tris[w++] = b + k;
            }
        }
        // 两端封口（可选，避免看到内部）
        int e0 = 0, e1 = seg * 4;
        tris[w++] = e0; tris[w++] = e0 + 1; tris[w++] = e0 + 2;
        tris[w++] = e0; tris[w++] = e0 + 2; tris[w++] = e0 + 3;
        tris[w++] = e1; tris[w++] = e1 + 2; tris[w++] = e1 + 1;
        tris[w++] = e1; tris[w++] = e1 + 3; tris[w++] = e1 + 2;

        // 让月牙质心落在网格原点（= 飞行轴上）：否则凸面偏移会让波看起来"没有朝玩家飞来"
        Vector3 centerSum = Vector3.zero;
        for (int i = 0; i < vs.Length; i++) centerSum += vs[i];
        Vector3 centerAvg = centerSum / Mathf.Max(1, vs.Length);
        for (int i = 0; i < vs.Length; i++) vs[i] -= centerAvg;

        Mesh m = new Mesh();
        m.name = "BladeArc_Runtime";
        m.vertices = vs;
        m.uv = uvs;
        m.normals = ns;
        m.triangles = tris;
        m.RecalculateBounds();
        cachedArcMeshSlab = m;
        cachedArcKey = key;
        return m;
    }

    private void ForceFullParticleReveal(Transform visual)
    {
        if (visual == null) return;
        ParticleSystem ps = visual.GetComponent<ParticleSystem>();
        if (ps == null) ps = visual.GetComponentInChildren<ParticleSystem>(true);
        if (ps == null) return;

        Gradient g = new Gradient();
        g.SetKeys(
            new GradientColorKey[]
            {
                new GradientColorKey(Color.white, 0f),
                new GradientColorKey(Color.white, 1f)
            },
            new GradientAlphaKey[]
            {
                new GradientAlphaKey(1f, 0f),
                new GradientAlphaKey(1f, 0.8f),
                new GradientAlphaKey(0f, 1f)
            });

        ParticleSystem.ColorOverLifetimeModule col = ps.colorOverLifetime;
        col.enabled = true;
        col.color = new ParticleSystem.MinMaxGradient(g);
    }

    private void OnDestroy()
    {
        if (hitbox != null) hitbox.OnHitAtPoint -= OnBladeHit;
    }

    private void Update()
    {
        if (dead) return;
        float dt = Time.deltaTime;
        if (dt <= 0f) return;

        if (!reflected)
        {
            lifeTimer += dt;
            flightTimer += dt;
            if (lifeTimer >= lifetime)
            {
                Despawn();
                return;
            }
            UpdateFlight(dt);
        }
        else
        {
            UpdateReflected(dt);
        }
    }

    /// <summary>未反弹：直线飞行 + 对地/对墙消失 + 高速防穿模兜底。</summary>
    private void UpdateFlight(float dt)
    {
        // 起飞加速段：表速度较慢时先快速冲出 BOSS 身边，避免与下一发刀气视觉重叠
        float curSpeed = speed;
        if (launchSpeed > speed && flightTimer < launchDuration) curSpeed = launchSpeed;
        float step = curSpeed * dt;
        Vector3 p = transform.position;

        // 前向扫掠：墙/地面阻挡（跳过玩家与 BOSS 自己——玩家交给 Hurtbox trigger 与回调）
        RaycastHit hit;
        if (Physics.SphereCast(p, forwardProbeRadius, direction, out hit, step + 0.2f, groundMask, QueryTriggerInteraction.Ignore)
            && !IsPlayer(hit.collider) && !IsAttacker(hit.collider))
        {
            Despawn();
            return;
        }

        // 向下探地：刀气飞到地面附近即消失
        RaycastHit groundHit;
        if (Physics.Raycast(p + Vector3.up * 0.2f, Vector3.down, out groundHit, 6f, groundMask, QueryTriggerInteraction.Ignore)
            && !IsPlayer(groundHit.collider) && !IsAttacker(groundHit.collider)
            && (p.y - groundHit.point.y) <= groundClearance)
        {
            Despawn();
            return;
        }

        // 高速防穿模兜底：直接对 Hurtbox 层再扫一次；命中会走 HitboxController 的去重/裁决链路，
        // 若结算后已销毁（dead）则不再前进。
        int hurtLayer = LayerMask.NameToLayer("Hurtbox");
        if (hurtLayer >= 0 && hitbox != null)
        {
            RaycastHit hurtHit;
            if (Physics.SphereCast(p, forwardProbeRadius, direction, out hurtHit, step + 0.2f, 1 << hurtLayer, QueryTriggerInteraction.Collide)
                && !IsAttacker(hurtHit.collider))
            {
                hitbox.OnChildTrigger(hurtHit.collider);
                if (dead) return;
            }
        }

        transform.position = p + direction * step;
    }

    /// <summary>反弹后：每帧朝 BOSS 当前位置修正方向（目标锁定），命中/超时结算一次。</summary>
    private void UpdateReflected(float dt)
    {
        reflectTimer += dt;

        if (bossRoot != null)
        {
            Vector3 aim = bossRoot.transform.position + Vector3.up * bossAimHeight;
            Vector3 d = aim - transform.position;
            if (d.sqrMagnitude > 0.0001f)
            {
                direction = d.normalized;
                transform.rotation = Quaternion.LookRotation(direction, Vector3.up);
            }
        }

        float step = speed * dt;
        transform.position += direction * step;

        // 1) 距离判定（保证一定打中：BOSS 在空中/下落也跟得上）
        if (bossRoot != null && !reflectedApplied)
        {
            Vector3 aimCenter = bossRoot.transform.position + Vector3.up * bossAimHeight;
            if (Vector3.Distance(transform.position, aimCenter) <= Mathf.Max(0.2f, reflectHitRadius))
            {
                ApplyReflectHit(bossRoot);
                return;
            }
        }

        // 2) 超时兜底：按命中结算一次（避免演出漏结算）
        if (!reflectedApplied && reflectTimer >= reflectMaxLifetime)
        {
            ApplyReflectHit(bossRoot);
        }
    }

    /// <summary>HitboxController 的命中回调（带接触点）。</summary>
    private void OnBladeHit(GameObject atk, GameObject battleAttribute, GameObject targetRoot, int providerDamage, Vector3 point)
    {
        if (dead) return;

        // 反弹状态：命中 BOSS → 结算 50/70（Idempotent）
        if (reflected)
        {
            ApplyReflectHit(targetRoot);
            return;
        }

        CombatHandler combat = targetRoot != null ? targetRoot.GetComponentInChildren<CombatHandler>() : null;
        if (combat == null)
        {
            // 刀气不做「直接扣血」旁路：受击/格挡/招架必须走 CombatHandler 的统一裁决。
            // 目标没有 CombatHandler 说明配置异常，只记录并销毁，避免绕过格挡偷偷扣血。
            Debug.LogWarning("[BossBlade] 目标没有 CombatHandler，刀气不结算：" +
                             (targetRoot != null ? targetRoot.name : "null"));
            Despawn();
            return;
        }

        // 走项目既有裁决链路（格挡/招架/破防/受击）；用表里的剑刃伤害，忽略 BattleAttributes 的 providerDamage。
        // guardChipDamage = 穿甲：格挡成功仍扣这份血（只出红晕，不播受击）。
        PlayerGuardController.GuardVerdict verdict = combat.HandleHitEx(atk, battleAttribute, targetRoot, damage, true, guardChipDamage);
        if (verdict == PlayerGuardController.GuardVerdict.Parry)
        {
            Reflect(targetRoot);
            return;
        }

        // Block（正常格挡：体力已扣、无伤害）/ Broken / Fail（正常受击已结算）→ 刀气消失
        Despawn();
    }

    /// <summary>
    /// 招架成功：原地镜像 + 目标锁定 BOSS（用户口径：一定会打在 BOSS 身上，不简单取反方向）。
    /// </summary>
    /// <param name="playerRoot">把刀气打回来的玩家根（反弹后归属玩家，供 HitboxController 找 BattleAttributes）</param>
    public void Reflect(GameObject playerRoot)
    {
        if (reflected) return;
        reflected = true;
        BattleLog.Mark("BLADE_REFLECT", "刀气被招架反弹");   // 探针：四弹刀气那一段
        reflectedApplied = false;
        reflectTimer = 0f;

        // 视觉镜像：只翻视觉子物体的 X 轴，飞行方向由目标锁定决定（别整体转 180°，那会飞回去）
        if (visualMirrorRoot != null)
        {
            Vector3 s = visualMirrorRoot.localScale;
            s.x = -Mathf.Abs(s.x);
            visualMirrorRoot.localScale = s;
        }

        // 归属改为玩家（player 根下必须有直挂的 BattleAttributes 子物体，项目现状满足）
        if (playerRoot != null)
        {
            attackerRoot = playerRoot;
            if (hitbox != null)
            {
                hitbox.attacker = playerRoot;
                hitbox.DisableHitbox();
                hitbox.EnableHitbox();   // 清 hitTargets + 重查 BattleAttributes
            }
        }

        // 弹开后的速度 = 来波速度 × 倍数（用户口径：两倍）；同时取消发射初速加成
        speed = Mathf.Max(0.01f, initSpeed * Mathf.Max(0.1f, reflectedSpeedMultiplier));
        launchSpeed = 0f;
        ApplyReflectedVisualColor();   // 反弹后变绿（用户口径）

        // 立刻朝 BOSS 转向（后续由 UpdateReflected 每帧修正）
        if (bossRoot != null)
        {
            Vector3 aim = bossRoot.transform.position + Vector3.up * bossAimHeight;
            Vector3 d = aim - transform.position;
            if (d.sqrMagnitude > 0.0001f)
            {
                direction = d.normalized;
                transform.rotation = Quaternion.LookRotation(direction, Vector3.up);
            }
        }

        ParticleSystem[] systems = GetComponentsInChildren<ParticleSystem>(true);
        for (int i = 0; i < systems.Length; i++)
        {
            if (systems[i] != null) systems[i].Play();
        }

        Debug.Log("[BossBlade] 招架反弹：刀气已锁定 BOSS（" + (bossRoot != null ? bossRoot.name : "null") + "）");
    }

    /// <summary>反弹命中结算（幂等）：直接扣 50 + 失衡 70，不询问 BOSS 防御（IDamageDefender）。</summary>
    private void ApplyReflectHit(GameObject targetRoot)
    {
        if (reflectedApplied) return;
        reflectedApplied = true;

        if (targetRoot != null)
        {
            // 2026-10-20 用户口径：走**正常失衡逻辑**（普通伤害 + 普通削韧 ⇒ 失衡缓速 + 特效由 BossAIController 正常触发）
            Health h = targetRoot.GetComponentInChildren<Health>();
            if (h != null) h.TakeDamage(reflectBossDamage);

            Poise p = targetRoot.GetComponentInChildren<Poise>();
            if (p != null) p.AddPoiseDamage(reflectBossPoise);
        }

        if (bossRoot != null)
        {
            Debug.Log("[BossBlade] 反弹命中 " + bossRoot.name + "：-" + reflectBossDamage + " 血 +" + reflectBossPoise.ToString("0.#") + " 失衡");
        }
        Despawn();
    }

    private bool IsPlayer(Collider c)
    {
        if (c == null) return false;
        if (c.CompareTag("Player")) return true;
        return c.GetComponentInParent<PlayerHurtController>() != null;
    }

    private bool IsAttacker(Collider c)
    {
        if (c == null || attackerRoot == null) return false;
        return c.transform.root.gameObject == attackerRoot;
    }

    /// <summary>销毁：先关 hitbox 与粒子，再 Destroy（销毁当帧不再结算）。</summary>
    private void Despawn()
    {
        if (dead) return;
        dead = true;
        if (hitbox != null)
        {
            hitbox.OnHitAtPoint -= OnBladeHit;
            hitbox.DisableHitbox();
        }
        ParticleSystem[] systems = GetComponentsInChildren<ParticleSystem>(true);
        for (int i = 0; i < systems.Length; i++)
        {
            if (systems[i] != null) systems[i].Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        }
        Destroy(gameObject);
    }
}

