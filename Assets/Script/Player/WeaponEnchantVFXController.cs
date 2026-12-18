using System.Collections.Generic;
using UnityEngine;
using UnityEngine.VFX;
using Script.Base.BattleAttribute;

/// <summary>
/// 武器周边特效控制器（VFX Graph 层，不含附魔纹路材质）。
///
/// 用途：把素材包 "Weapon Effects Vol.1" 的周边粒子特效挂到武器上，按战意分档播放。
/// - 玩家武士刀（挂在 SM_Katana01 上，挂点 = SlashSocket）：
///     &lt;100% 全关 → ≥100% 播 will100Effect（v5 电/烟/火）→ ≥200% 改播 will200Effect（v4 螺旋/黏液，同时停 v5）
/// - BOSS 大剑（挂在 GreatSwordRoot 上，alwaysOn = true）：常驻播放 will100Effect，不看战意。
///
/// 切档只用 VisualEffect.Play() / Stop()：
///   Stop() 只停"发射"，已经发射的粒子按自身寿命自然消散 → 降档是消散而不是硬切；
///   因此这里不会用 SetActive(false)（会让整套粒子瞬间消失），也不会用 Reinit()（硬重置）。
///
/// 性能：仅在"档位发生变化"的那一帧操作特效；Update 里只有一次浮点比较 + 一次整数比较，
///       不做任何遍历、不产生每帧 GC（不 new、不字符串拼接、不 GetComponents）。
///
/// 顿帧：默认不干预（BOSS 战会改 Time.timeScale，VFX Graph 会跟着一起变速）。
///       需要"卡肉时冻结本体附魔"再把 freezeDuringHitstop 打开——它只改 VisualEffect.playRate，
///       绝不触碰 Time.timeScale 等全局时间。
///
/// ============================ 本轮新增（两个功能） ============================
///
/// 【功能一】刀身弯曲贴合（分段拟合）
///   问题：武士刀刀身是弯的（实测刀尖相对护手在 Z 方向偏 ~6.3cm），而 VFX Graph 的出生体积是
///         沿 +Y 的直筒，所以越靠刀尖越偏离刀身。
///   做法：和武士刀 hitbox 的"分段胶囊"同一个思路——把整根刀沿 +Y 切成 N 段，
///         每段是一个独立的 VisualEffect 副本（同一份 VFX Graph 资产），
///         摆在该段曲线的中点、并把自身 +Y 转到该段弦方向；
///         同时把各系统的出生体积改成"只在段内"（Y 长度 = 本段弦长，盒子以段心为原点）。
///         段与段之间留 segmentOverlap 的重叠，避免接缝。
///   调控位置：Inspector → 本组件 → "③ 刀身弯曲贴合"。改完曲线参数后，右键组件标题 →
///             "重建特效分段"（Play 模式下才能立刻看到；编辑模式不重建）。
///
/// 【功能二】全部件尺寸 / 粗细调控
///   调控位置：Inspector → 本组件 → "① 尺寸总控" 和 "② 各部件倍率"。
///     · sizeScale   ：一次性放大/缩小【所有】部件的粒子大小（默认 1 = 不动）。
///     · girthScale  ：一次性放大/缩小【所有】出生体积的横截面 X/Z（特效"从刀身多粗的一束里生出"）。
///     · smokeMul / electricityMul / electricityGlowMul / sparksMul / flamesMul
///                   ：v5（100% 档）各部件单独倍率。
///     · particlesMul / gooMul / spiralMul
///                   ：v4（200% 档）各部件单独倍率。
///     · spiralRadiusMul
///                   ：v4（200% 档）螺旋【环绕半径】倍率——流线离刀身多远。
///                     spiralMul 只改每条流线自身的粗细/长短，二者职责不同。
///   最终值 = prefab 上的原值 × sizeScale × 该部件倍率。
///   Play 模式下改这些倍率是【实时生效】的（OnValidate 里重刷），不需要重新进入 Play。
/// ==============================================================================
/// </summary>
public class WeaponEnchantVFXController : MonoBehaviour
{
    private const int MaxSegments = 8;

    // ---------------------------------------------------------------- 引用
    [Header("引用")]
    [Tooltip("战意组件。留空则自动到 transform.root 层级里查找 BattleWill（玩家下的 BattleAttributes）")]
    [SerializeField] private BattleWill battleWill;

    [Tooltip("武器根 Transform。留空 = 本物体")]
    [SerializeField] private Transform weapon;

    [Tooltip("挂点名字：在 weapon 下查找（先直系子物体，再递归），找不到就退回 weapon 本身。玩家刀 = SlashSocket，BOSS 大剑 = GreatSwordRoot")]
    [SerializeField] private string anchorName = "SlashSocket";

    [Tooltip("100% 档特效（v5：电/烟/火，挂在挂点下）。开启分段拟合后，它就是第 1 段，其余段是它的运行时副本。")]
    [SerializeField] private VisualEffect will100Effect;

    [Tooltip("200% 档特效（v4：螺旋/黏液，挂在同一个挂点下；与 100% 档二选一播放）")]
    [SerializeField] private VisualEffect will200Effect;

    [Tooltip("常驻播放（BOSS 大剑用）：不看战意，进入场景就一直播 will100Effect")]
    [SerializeField] private bool alwaysOn = false;

    [Tooltip("【附魔点光·100% 档】可选：100% 档亮起时点亮的点光（挂在武器上，让刀身照亮周围）。留空 = 不加点光")]
    [SerializeField] private Light will100Light;

    [Tooltip("【附魔点光·200% 档】可选：200% 档亮起时点亮的点光。留空 = 不加点光")]
    [SerializeField] private Light will200Light;

    [Tooltip("附魔点光强度（点光开启时写入 intensity）")]
    [SerializeField, Range(0f, 20f)] private float enchantLightIntensity = 3f;

    // ---------------------------------------------------------------- 战意阈值
    [Header("战意阈值")]
    [Tooltip("第一档触发线（战意 100%）")]
    [SerializeField] private float threshold100 = 100f;

    [Tooltip("第二档触发线（战意 200%）")]
    [SerializeField] private float threshold200 = 200f;

    // ---------------------------------------------------------------- 卡肉
    [Header("卡肉（Hitstop）")]
    [Tooltip("卡肉期间是否冻结本特效。默认关：不动全局时间，也不额外干预")]
    [SerializeField] private bool freezeDuringHitstop = false;

    // ================================================================ 功能二：尺寸调控
    [Header("① 尺寸总控（粗细）—— 一次性调全部部件")]
    [Tooltip("【总粗细】所有部件“粒子大小”的统一倍率。1 = 保持 prefab 原值；2 = 整体粗一倍。")]
    [SerializeField, Range(0.05f, 4f)] private float sizeScale = 1f;

    [Tooltip("【体积粗细】所有部件“出生体积横截面(X/Z)”的统一倍率，决定特效从刀身多粗的一束里冒出来。1 = 保持原值。")]
    [SerializeField, Range(0.05f, 5f)] private float girthScale = 1f;

    [Header("② 各部件倍率（在总控之上再乘一次；1 = 不动）")]
    [Tooltip("烟雾粒子大小倍率（v5 与 v4 通用）")]
    [SerializeField, Range(0.05f, 5f)] private float smokeMul = 1f;

    [Tooltip("电光闪电本体大小倍率（ElectricitySize，v5）")]
    [SerializeField, Range(0.05f, 5f)] private float electricityMul = 1f;

    [Tooltip("电光光晕大小倍率（ElectricityGlowSize，v5）")]
    [SerializeField, Range(0.05f, 5f)] private float electricityGlowMul = 1f;

    [Tooltip("火花大小倍率（SparksSize，v5）")]
    [SerializeField, Range(0.05f, 5f)] private float sparksMul = 1f;

    [Tooltip("火焰大小倍率（FlamesSize，v5）")]
    [SerializeField, Range(0.05f, 5f)] private float flamesMul = 1f;

    [Tooltip("200% 档：浮尘粒子大小倍率（ParticlesSize，v4）")]
    [SerializeField, Range(0.05f, 5f)] private float particlesMul = 1f;

    [Tooltip("200% 档：黏液大小倍率（GooSize，v4）")]
    [SerializeField, Range(0.05f, 5f)] private float gooMul = 1f;

    [Tooltip("200% 档：螺旋粒子大小倍率（ParticlesSpiralSize，v4）。只改每条流线自身的粗细/长短，不改变流线离刀身的距离")]
    [SerializeField, Range(0.05f, 5f)] private float spiralMul = 1f;

    [Tooltip("200% 档：螺旋【环绕半径】倍率（ParticlesSpiralBoundaries 的 X/Z 横截面）。这才是“流线离刀身多远”的开关：调小 = 贴着刀身环绕；调大 = 像棒子一样鼓起来。0.25 = 贴刀身推荐值，1 = 素材原值（偏粗）。最终半径 = 原值 × girthScale × 本倍率")]
    [SerializeField, Range(0.05f, 5f)] private float spiralRadiusMul = 0.25f;

    // ================================================================ 功能一：刀身弯曲贴合
    [Header("③ 刀身弯曲贴合（分段拟合，参考 hitbox 分段胶囊）")]
    [Tooltip("是否按刀身曲线把特效切成多段。关 = 保持原来的直筒（BOSS 大剑请关掉）。")]
    [SerializeField] private bool followBladeCurve = false;

    [Tooltip("分几段。1 = 不分段；3 = 与武士刀 hitbox 一致。段数越多越贴合，但 VFX 实例数 = 段数（开销同倍增长）。")]
    [SerializeField, Range(1, MaxSegments)] private int curveSegments = 1;

    [Tooltip("特效沿 VFX 局部 +Y 的起点（米）。武士刀 = 0.1（护手附近）。")]
    [SerializeField] private float bladeStart = 0.1f;

    [Tooltip("特效沿 VFX 局部 +Y 的终点（米）。武士刀 = 1.0（刀尖）。")]
    [SerializeField] private float bladeEnd = 1f;

    [Tooltip("刀尖相对起点的偏移向量（VFX 局部空间）。武士刀实测 = (0, 0, -0.063)；零向量 = 直刀。")]
    [SerializeField] private Vector3 bladeTipOffset = new Vector3(0f, 0f, -0.063f);

    [Tooltip("弯曲形状指数：偏移(t) = bladeTipOffset * t^指数，t 为 0..1 的刀刃参数。武士刀实测拟合 ≈ 2.8。")]
    [SerializeField, Range(1f, 4f)] private float curveExponent = 2.8f;

    [Tooltip("相邻段的重叠系数（>1 可消除段与段之间的接缝）。")]
    [SerializeField, Range(1f, 2f)] private float segmentOverlap = 1.15f;

    [Header("④ 部件开关")]
    [Tooltip("火花（v5 的 SPARKS：刀身上的闪光 + 被电光打散后向外飞散的火星）。取消勾选 = 强制 SparksRate 与 SparksSize 都置 0，火花彻底不出现。默认勾选 = 按 prefab 里的数值走（武士刀 100% prefab 里已设为 0，即关闭）。")]
    [SerializeField] private bool sparksEnabled = true;

    // ================================================================ 运行时状态
    /// <summary>当前档位：0 = 全关，1 = 100% 档，2 = 200% 档。int.MinValue = 尚未求值。</summary>
    private int currentTier = int.MinValue;

    /// <summary>上一帧的卡肉状态（null = 还没写过 playRate）。</summary>
    private bool hitstopFrozen;

    /// <summary>是否已经记录过卡肉状态（用 bool 而非 bool?，避免装箱）。</summary>
    private bool hitstopInitialised;

    /// <summary>是否已经构建过（分段 + 记录原始值）。</summary>
    private bool built;

    /// <summary>突刺「借用 200%」覆盖位：true 时把本帧 desired 下限抬到 200% 档（见 SetThrustOverride）。</summary>
    private bool thrustOverride;

    [Tooltip("突刺借用开启时立刻从 0 帧重启 200% 附魔（Reinit+Play），让「按下 E 的瞬间」就能看到特效，" +
             "而不是等 VFX Graph 自己的上升段。已在 200% 档时不重启（保持「已经 200% 就完全不动」）")]
    [SerializeField] private bool thrustCrispStart = true;

    [Tooltip("突刺借用开启时的预热秒数（VisualEffect.Simulate 快进）：让粒子在按下 E 的当帧就已经存在，" +
             "前摇很短时也看得到附魔。0 = 不预热（图冷启动，前摇里可能看不到）")]
    [SerializeField] private float thrustPrewarm = 1.2f;

    [Tooltip("突刺借用收尾上限（秒）：还档后残余粒子最多再活这么久，超时直接停掉并关闭组件" +
             "（绝不能用 Reinit——会重启特效）⇒ 保证「突刺结束后 0.3s 内附魔消失」")]
    [SerializeField] private float thrustFadeOut = 0.3f;

    /// <summary>收尾清理的代次：期间又开新突刺就作废旧的清理（见 ClearThrustResidueAfter）。</summary>
    private int thrustGeneration;

    private TierData tier100;
    private TierData tier200;

    /// <summary>运行时生成的段副本（用于重建时销毁；第 1 段是原物体，不在这个列表里）。</summary>
    private readonly List<GameObject> spawnedSegments = new List<GameObject>();

    // ================================================================ 属性名表（v5 / v4 通用，靠 HasFloat/HasVector3 过滤）
    private static readonly string[] SplitVolumes =
    {
        "ElectricityBoundaries", "SmokeBoundaries", "SparksBoundaries", "FlamesBoundaries",
        "ParticlesBoundaries", "GooBoundaries"
    };

    /// <summary>只在刀身某处的小体积（不跟着分段切，只留在它原来所属的那一段）。</summary>
    private static readonly string[] DetailVolumes = { "ParticlesSpiralBoundaries" };

    /// <summary>方向球（center + radius）：只跟着段心平移，半径按 girthScale 缩放。</summary>
    private static readonly string[] DirectionVolumes = { "ElectricityDirection" };

    private static readonly string[] SizeProperties =
    {
        "ElectricitySize", "ElectricityGlowSize", "SmokeSize", "SparksSize", "FlamesSize",
        "ParticlesSize", "GooSize", "ParticlesSpiralSize"
    };

    /// <summary>一个档位构建后的数据：段实例 + 从 prefab 读到的原始值。</summary>
    private sealed class TierData
    {
        public VisualEffect[] segments = new VisualEffect[0];
        public Dictionary<string, float> baseFloat = new Dictionary<string, float>();
        public Dictionary<string, Vector3> baseVec = new Dictionary<string, Vector3>();

        /// <summary>分段信息（未分段时为 null）。</summary>
        public float[] segChord;
        public Quaternion[] segRot;
        public Vector3[] segMid;
    }

    // ================================================================ Unity 生命周期
    private void Awake()
    {
        ResolveReferences();
        Build();
        ApplyAll();
    }

    private void OnEnable()
    {
        currentTier = int.MinValue;
        hitstopInitialised = false;
        if (!built) Build();
        ApplyAll();
        RefreshTier();
    }

    private void Start()
    {
        RefreshTier();
    }

    private void Update()
    {
        if (freezeDuringHitstop) TickHitstop();
        RefreshTier();
    }

#if UNITY_EDITOR
    /// <summary>Play 模式下改倍率实时生效（编辑器专用）。</summary>
    private void OnValidate()
    {
        if (!Application.isPlaying || !built) return;
        ApplyAll();
    }
#endif

    /// <summary>
    /// 解析引用：武器根 / 挂点（带兜底）/ 战意组件。只在 Awake / OnEnable 调用，不参与每帧。
    /// </summary>
    private void ResolveReferences()
    {
        try
        {
            if (weapon == null) weapon = transform;

            if (!string.IsNullOrEmpty(anchorName))
            {
                Transform anchor = weapon.Find(anchorName);
                if (anchor == null) anchor = FindDeep(weapon, anchorName);
                if (anchor != null) weapon = anchor;
            }

            if (battleWill == null)
            {
                Transform root = transform.root;
                if (root != null) battleWill = root.GetComponentInChildren<BattleWill>(true);
            }
            if (battleWill == null) battleWill = GetComponentInParent<BattleWill>(true);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[WeaponEnchantVFXController] 引用解析失败（已忽略）：" + e.Message, this);
        }
    }

    /// <summary>递归按名字找子物体（Transform.Find 只看直系子物体，这里做兜底）。</summary>
    private static Transform FindDeep(Transform parent, string name)
    {
        int count = parent.childCount;
        for (int i = 0; i < count; i++)
        {
            Transform child = parent.GetChild(i);
            if (child.name == name) return child;
            Transform nested = FindDeep(child, name);
            if (nested != null) return nested;
        }
        return null;
    }

    // ================================================================ 档位
    /// <summary>求当前应该处于的档位，与当前档位不同才切（档位不变时零开销）。</summary>
    private void RefreshTier()
    {
        int desired;
        if (alwaysOn)
        {
            desired = 1;
        }
        else
        {
            if (battleWill == null) return;
            float will = battleWill.GetCurrentWill();
            desired = will >= threshold200 ? 2 : (will >= threshold100 ? 1 : 0);

            // 突刺借用 200%（覆盖位）：只在「当前战意不足 200%」时把档位抬到 200% 档。
            // 为什么不从外部直接调 ApplyTier/ForceTier：本方法每帧按战意重算 desired，外部强开的档位
            // 下一帧就被改回去（突刺只会闪一帧）。写成覆盖位后，战意本身 ≥200% 时 desired 仍是 2
            // == currentTier ⇒ 不调用 ApplyTier ⇒ 特效实例不重建（即「已经 200% 就完全不动」）。
            if (thrustOverride && desired < 2) desired = 2;
        }

        if (desired != currentTier) ApplyTier(desired);
    }

    /// <summary>
    /// 突刺期间「借用 200% 战意附魔」的开关（由 PlayerSkill 在突刺开始/收尾时调用）。
    /// 幂等：重复置同值不会重启特效——档位只在 desired != currentTier 时才切。
    /// </summary>
    public void SetThrustOverride(bool on)
    {
        if (thrustOverride == on) return;
        thrustOverride = on;

        int before = currentTier;
        RefreshTier(); // 立即生效：开=本帧切到 200% 档；关=本帧回到与当前战意一致的档位

        // 「按下 E 的瞬间就要看到附魔」：本帧刚切到 200% 档时再 Reinit+Play 一次，让 VFX Graph 从 0 帧起播
        // （否则要等它自己的上升段，观感是「按了没反应、过一会儿才亮」——用户第六轮反馈）。
        // 本来就在 200% 档时 before == 2 ⇒ 不重启，保持「已经 200% 就完全不动」。
        if (on && thrustCrispStart && before != 2 && currentTier == 2)
        {
            RestartEffect(tier200);
        }

        if (!on)
        {
            // 收尾：Stop 只停「发射」，已发射粒子按自身寿命消散（用户反馈：突刺结束后还亮着）。
            // 这里加一个兜底计时，thrustFadeOut 秒后若仍未处于 200% 档（战意没真到 200%、也没开新突刺），
            // 直接 Stop + 关组件 ⇒ 保证「突刺结束后 0.3s 内附魔消失」。
            thrustGeneration++;
            StartCoroutine(ClearThrustResidueAfter(tier200, Mathf.Max(0f, thrustFadeOut), thrustGeneration));
        }
    }

    /// <summary>兜底清理：delay 秒后若突刺借用已关、且当前不在 200% 档，就 Stop + 关组件（立刻不可见；**不能用 Reinit**，它会重启特效）。</summary>
    private System.Collections.IEnumerator ClearThrustResidueAfter(TierData data, float delay, int generation)
    {
        if (delay > 0f) yield return new WaitForSeconds(delay);
        if (generation != thrustGeneration) yield break;      // 期间又开了新突刺 ⇒ 作废本次清理
        if (thrustOverride || currentTier == 2) yield break;  // 已回到 200% 档（战意真的满了）⇒ 不动
        if (data == null || data.segments == null) yield break;

        for (int i = 0; i < data.segments.Length; i++)
        {
            VisualEffect vfx = data.segments[i];
            if (vfx == null) continue;
            try
            {
                // ⚠ 收尾**绝不能**用 Reinit：Reinit 会重新启动 VFX Graph ⇒ 附魔消失后又自己亮起来并一直亮着
                //（第九轮 BUG：战意没到 200%、突刺结束后附魔永久复现）。直接关组件 = 立刻不可见且不会重启。
                vfx.Stop();
                vfx.enabled = false;
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[WeaponEnchantVFXController] 突刺附魔收尾清理失败（已忽略）：" + e.Message, this);
            }
        }
    }

    /// <summary>
    /// 清空 → 从头播放 → **预热快进**：只用于「必须立刻看到」的场景（突刺借用）。
    /// 为什么要 Simulate：突刺前摇很短，VFX Graph 冷启动时粒子还没生成出来，玩家会觉得「按了没附魔」；
    /// VisualEffect.Simulate(step, count) 把图快进若干秒 ⇒ 按下当帧就已经是有粒子的状态。
    /// </summary>
    private void RestartEffect(TierData data)
    {
        if (data == null || data.segments == null) return;
        for (int i = 0; i < data.segments.Length; i++)
        {
            VisualEffect vfx = data.segments[i];
            if (vfx == null) continue;
            try
            {
                if (!vfx.enabled) vfx.enabled = true;
                vfx.Reinit();
                vfx.playRate = 1f;
                vfx.pause = false;
                vfx.Play();
                int steps = Mathf.Clamp(Mathf.RoundToInt(thrustPrewarm * 60f), 1, 240);
                vfx.Simulate(1f / 60f, (uint)steps);   // 60Hz 小步长快进，比一次大步更接近真实演化
            }
            catch (System.Exception e)
            {
                Debug.LogWarning("[WeaponEnchantVFXController] 突刺附魔预热失败（已忽略）：" + e.Message, this);
            }
        }
    }

    /// <summary>是否 alwaysOn（常开档）实例——PlayerSkill 解析引用时用来跳过这类实例。</summary>
    public bool IsAlwaysOn => alwaysOn;

    /// <summary>切档：任意时刻只有一个档位处于"发射中"。</summary>
    private void ApplyTier(int tier)
    {
        currentTier = tier;
        try
        {
            if (tier == 2)
            {
                StopTier(tier100);
                PlayTier(tier200);
            }
            else if (tier == 1)
            {
                StopTier(tier200);
                PlayTier(tier100);
            }
            else
            {
                StopTier(tier100);
                StopTier(tier200);
            }

            ApplyTierLights(tier);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[WeaponEnchantVFXController] 切换附魔档位失败（已忽略）：" + e.Message, this);
        }
    }

    /// <summary>按档位点亮/熄灭附魔点光（可选引用；留空即跳过）。档位 0 = 两盏都灭。</summary>
    private void ApplyTierLights(int tier)
    {
        if (will100Light != null)
        {
            bool on = tier == 1;
            will100Light.enabled = on;
            if (on) will100Light.intensity = enchantLightIntensity;
        }

        if (will200Light != null)
        {
            bool on = tier == 2;
            will200Light.enabled = on;
            if (on) will200Light.intensity = enchantLightIntensity;
        }
    }

    private void PlayTier(TierData data)
    {
        if (data == null) return;
        VisualEffect[] segs = data.segments;
        if (segs == null) return;
        for (int i = 0; i < segs.Length; i++) PlayEffect(segs[i]);
    }

    private void StopTier(TierData data)
    {
        if (data == null) return;
        VisualEffect[] segs = data.segments;
        if (segs == null) return;
        for (int i = 0; i < segs.Length; i++) StopEffect(segs[i]);
    }

    private void PlayEffect(VisualEffect vfx)
    {
        if (vfx == null) return;
        if (!vfx.enabled) vfx.enabled = true;   // 收尾时会 enabled=false，这里必须恢复（否则下次突刺不亮）
        vfx.playRate = 1f;
        vfx.pause = false;
        vfx.Play();
    }

    /// <summary>只停发射：已发射粒子自然消散（不 SetActive、不 Reinit）。</summary>
    private void StopEffect(VisualEffect vfx)
    {
        if (vfx == null) return;
        vfx.Stop();
    }

    /// <summary>卡肉开关：只在冻结状态翻转的那一帧写 playRate。</summary>
    private void TickHitstop()
    {
        HitstopManager manager = HitstopManager.Instance;
        bool frozen = manager != null && manager.IsFrozen;
        if (hitstopInitialised && frozen == hitstopFrozen) return;

        hitstopInitialised = true;
        hitstopFrozen = frozen;
        float rate = frozen ? 0f : 1f;
        try
        {
            SetPlayRate(tier100, rate);
            SetPlayRate(tier200, rate);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[WeaponEnchantVFXController] 卡肉冻结附魔失败（已忽略）：" + e.Message, this);
        }
    }

    private static void SetPlayRate(TierData data, float rate)
    {
        if (data == null || data.segments == null) return;
        for (int i = 0; i < data.segments.Length; i++)
        {
            if (data.segments[i] != null) data.segments[i].playRate = rate;
        }
    }

    /// <summary>手动强制档位（调试/剧情用）：0 全关，1 播 100%，2 播 200%。</summary>
    public void ForceTier(int tier)
    {
        ApplyTier(tier);
    }

    /// <summary>运行时（或改了曲线参数后）重建分段。Inspector 右键组件 → "重建特效分段"。</summary>
    [ContextMenu("重建特效分段")]
    public void Rebuild()
    {
        for (int i = 0; i < spawnedSegments.Count; i++)
        {
            if (spawnedSegments[i] != null)
            {
                if (Application.isPlaying) Destroy(spawnedSegments[i]);
                else DestroyImmediate(spawnedSegments[i]);
            }
        }
        spawnedSegments.Clear();
        tier100 = null;
        tier200 = null;
        built = false;
        Build();
        ApplyAll();
        currentTier = int.MinValue;
        RefreshTier();
    }

    // ================================================================ 构建：分段 + 记录原始值
    private void Build()
    {
        if (built) return;
        built = true;
        try
        {
            tier100 = BuildTier(will100Effect);
            tier200 = BuildTier(will200Effect);
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[WeaponEnchantVFXController] 构建附魔分段失败（已忽略）：" + e.Message, this);
        }
    }

    private TierData BuildTier(VisualEffect src)
    {
        TierData data = new TierData();
        if (src == null) return data;

        // ---- 1) 先记录 prefab 上的原始值（必须在改动任何实例之前读完） ----
        for (int i = 0; i < SizeProperties.Length; i++)
        {
            string n = SizeProperties[i];
            if (src.HasFloat(n)) data.baseFloat[n] = src.GetFloat(n);
        }
        for (int i = 0; i < SplitVolumes.Length; i++) CaptureVolume(src, data, SplitVolumes[i]);
        for (int i = 0; i < DetailVolumes.Length; i++) CaptureVolume(src, data, DetailVolumes[i]);
        for (int i = 0; i < DirectionVolumes.Length; i++)
        {
            string p = DirectionVolumes[i];
            if (src.HasVector3(p + "_center")) data.baseVec[p + "_center"] = src.GetVector3(p + "_center");
            if (src.HasFloat(p + "_radius")) data.baseFloat[p + "_radius"] = src.GetFloat(p + "_radius");
        }

        // ---- 2) 不需要分段：原样应用调控 ----
        int count = followBladeCurve ? Mathf.Clamp(curveSegments, 1, MaxSegments) : 1;
        if (count <= 1)
        {
            data.segments = new VisualEffect[] { src };
            ApplySingle(src, data);
            return data;
        }

        // ---- 3) 分段：第 1 段复用原物体，其余是运行时副本 ----
        Transform parent = src.transform.parent != null ? src.transform.parent : src.transform;
        Vector3 basePos = src.transform.localPosition;
        Quaternion baseRot = src.transform.localRotation;

        VisualEffect[] segs = new VisualEffect[count];
        data.segChord = new float[count];
        data.segRot = new Quaternion[count];
        data.segMid = new Vector3[count];

        for (int i = 0; i < count; i++)
        {
            VisualEffect vfx;
            if (i == 0)
            {
                vfx = src;
            }
            else
            {
                GameObject clone = Instantiate(src.gameObject, parent);
                clone.name = src.gameObject.name + "_Seg" + i;
                spawnedSegments.Add(clone);
                vfx = clone.GetComponent<VisualEffect>();
                if (vfx == null)
                {
                    Debug.LogWarning("[WeaponEnchantVFXController] 段副本上没有 VisualEffect，已跳过。", this);
                    continue;
                }
            }

            float t0 = (float)i / count;
            float t1 = (float)(i + 1) / count;
            Vector3 p0 = CurvePoint(t0);
            Vector3 p1 = CurvePoint(t1);
            Vector3 mid = (p0 + p1) * 0.5f;
            Vector3 delta = p1 - p0;
            float chord = delta.magnitude;
            if (chord < 1e-4f) chord = 1e-4f;
            Quaternion rot = Quaternion.FromToRotation(Vector3.up, delta / chord);

            // 曲线是在 src 的局部空间里定义的：父空间位置 = basePos + baseRot * mid
            Transform st = vfx.transform;
            st.localPosition = basePos + baseRot * mid;
            st.localRotation = baseRot * rot;

            data.segChord[i] = chord;
            data.segRot[i] = rot;
            data.segMid[i] = mid;
            segs[i] = vfx;
        }

        data.segments = segs;
        for (int i = 0; i < segs.Length; i++)
        {
            if (segs[i] != null) ApplySegment(segs[i], data, i, count, data.segChord[i], data.segRot[i], data.segMid[i]);
        }
        return data;
    }

    private static void CaptureVolume(VisualEffect src, TierData data, string prefix)
    {
        if (src.HasVector3(prefix + "_center")) data.baseVec[prefix + "_center"] = src.GetVector3(prefix + "_center");
        if (src.HasVector3(prefix + "_size")) data.baseVec[prefix + "_size"] = src.GetVector3(prefix + "_size");
        string rate = RateOf(prefix);
        if (src.HasFloat(rate)) data.baseFloat[rate] = src.GetFloat(rate);
    }

    /// <summary>"ElectricityBoundaries" → "ElectricityRate"。</summary>
    private static string RateOf(string boundariesName)
    {
        const string suffix = "Boundaries";
        if (boundariesName.EndsWith(suffix, System.StringComparison.Ordinal))
            return boundariesName.Substring(0, boundariesName.Length - suffix.Length) + "Rate";
        return boundariesName + "Rate";
    }

    // ================================================================ 应用
    private void ApplyAll()
    {
        if (!built) return;
        ApplyTierData(tier100);
        ApplyTierData(tier200);
    }

    private void ApplyTierData(TierData data)
    {
        if (data == null || data.segments == null) return;
        int count = data.segments.Length;
        for (int i = 0; i < count; i++)
        {
            VisualEffect vfx = data.segments[i];
            if (vfx == null) continue;
            if (data.segChord != null && i < data.segChord.Length)
                ApplySegment(vfx, data, i, count, data.segChord[i], data.segRot[i], data.segMid[i]);
            else
                ApplySingle(vfx, data);
        }
    }

    /// <summary>不分段：只按倍率改尺寸，体积只改横截面。</summary>
    private void ApplySingle(VisualEffect vfx, TierData data)
    {
        if (vfx == null) return;

        for (int i = 0; i < SplitVolumes.Length; i++)
        {
            string prefix = SplitVolumes[i];
            Vector3 c, s;
            if (!data.baseVec.TryGetValue(prefix + "_center", out c)) continue;
            if (!data.baseVec.TryGetValue(prefix + "_size", out s)) continue;
            vfx.SetVector3(prefix + "_center", c);
            vfx.SetVector3(prefix + "_size", new Vector3(s.x * girthScale, s.y, s.z * girthScale));
        }

        for (int i = 0; i < DirectionVolumes.Length; i++)
        {
            string prefix = DirectionVolumes[i];
            Vector3 c;
            if (data.baseVec.TryGetValue(prefix + "_center", out c)) vfx.SetVector3(prefix + "_center", c);
            float r;
            if (data.baseFloat.TryGetValue(prefix + "_radius", out r)) vfx.SetFloat(prefix + "_radius", r * girthScale);
        }

        for (int i = 0; i < DetailVolumes.Length; i++)
        {
            string prefix = DetailVolumes[i];
            Vector3 s;
            if (data.baseVec.TryGetValue(prefix + "_size", out s))
            {
                // 螺旋出生体积：X/Z = 环绕半径（girthScale × 螺旋专用倍率），Y = 沿刀身的出生带。
                // Y 故意不随粗细缩放——否则调"粗细"会连带改变螺旋沿刀身的覆盖长度（旧版就是这个原因）。
                float radius = girthScale * spiralRadiusMul;
                vfx.SetVector3(prefix + "_size", new Vector3(s.x * radius, s.y, s.z * radius));
            }
        }

        ApplySizes(vfx, data);
        ApplyToggles(vfx);
    }

    /// <summary>分段：盒子以"段心"为原点，Y 长度 = 本段弦长，X/Z 按 girthScale；发射率按段数均摊。</summary>
    private void ApplySegment(VisualEffect vfx, TierData data, int index, int count, float chord, Quaternion rot, Vector3 mid)
    {
        if (vfx == null) return;

        for (int i = 0; i < SplitVolumes.Length; i++)
        {
            string prefix = SplitVolumes[i];
            Vector3 c, s;
            if (!data.baseVec.TryGetValue(prefix + "_center", out c)) continue;
            if (!data.baseVec.TryGetValue(prefix + "_size", out s)) continue;
            vfx.SetVector3(prefix + "_center", new Vector3(c.x, 0f, c.z));
            vfx.SetVector3(prefix + "_size", new Vector3(s.x * girthScale, chord * segmentOverlap, s.z * girthScale));

            string rate = RateOf(prefix);
            float baseRate;
            if (data.baseFloat.TryGetValue(rate, out baseRate)) vfx.SetFloat(rate, baseRate / count);
        }

        for (int i = 0; i < DirectionVolumes.Length; i++)
        {
            string prefix = DirectionVolumes[i];
            Vector3 c;
            if (data.baseVec.TryGetValue(prefix + "_center", out c)) vfx.SetVector3(prefix + "_center", new Vector3(c.x, 0f, c.z));
            float r;
            if (data.baseFloat.TryGetValue(prefix + "_radius", out r)) vfx.SetFloat(prefix + "_radius", r * girthScale);
        }

        for (int i = 0; i < DetailVolumes.Length; i++)
        {
            string prefix = DetailVolumes[i];
            Vector3 c, s;
            if (!data.baseVec.TryGetValue(prefix + "_center", out c)) continue;
            string rate = RateOf(prefix);
            float baseRate;
            bool hasRate = data.baseFloat.TryGetValue(rate, out baseRate);

            if (index != OwnerSegmentOf(c.y, count))
            {
                if (hasRate) vfx.SetFloat(rate, 0f);
                continue;
            }

            // 把 src 局部空间的中心点换算到本段的局部空间：L = rot⁻¹ (X - mid)
            vfx.SetVector3(prefix + "_center", Quaternion.Inverse(rot) * (c - mid));
            if (data.baseVec.TryGetValue(prefix + "_size", out s))
            {
                // 与 ApplySingle 同理：只缩放 X/Z 环绕半径，Y（沿刀身的出生带）保持原值。
                float radius = girthScale * spiralRadiusMul;
                vfx.SetVector3(prefix + "_size", new Vector3(s.x * radius, s.y, s.z * radius));
            }
            if (hasRate) vfx.SetFloat(rate, baseRate);
        }

        ApplySizes(vfx, data);
        ApplyToggles(vfx);
    }

    /// <summary>各部件粒子大小 = prefab 原值 × sizeScale × 该部件倍率。</summary>
    private void ApplySizes(VisualEffect vfx, TierData data)
    {
        if (vfx == null) return;
        for (int i = 0; i < SizeProperties.Length; i++)
        {
            string n = SizeProperties[i];
            float baseValue;
            if (!data.baseFloat.TryGetValue(n, out baseValue)) continue;
            vfx.SetFloat(n, baseValue * sizeScale * MulOf(n));
        }
    }

    /// <summary>部件开关：火花关掉时，把发射率与大小都压到 0（v5 里两套 SPARKS 系统共用 SparksSize）。</summary>
    private void ApplyToggles(VisualEffect vfx)
    {
        if (vfx == null) return;

        if (!sparksEnabled)
        {
            if (vfx.HasFloat("SparksRate")) vfx.SetFloat("SparksRate", 0f);
            if (vfx.HasFloat("SparksSize")) vfx.SetFloat("SparksSize", 0f);
        }
    }

    private float MulOf(string sizeName)
    {
        switch (sizeName)
        {
            case "ElectricitySize": return electricityMul;
            case "ElectricityGlowSize": return electricityGlowMul;
            case "SmokeSize": return smokeMul;
            case "SparksSize": return sparksMul;
            case "FlamesSize": return flamesMul;
            case "ParticlesSize": return particlesMul;
            case "GooSize": return gooMul;
            case "ParticlesSpiralSize": return spiralMul;
        }
        return 1f;
    }

    // ================================================================ 曲线
    /// <summary>刀刃参数 t（0 = 起点，1 = 刀尖）对应的中心线点（src 局部空间）。</summary>
    private Vector3 CurvePoint(float t)
    {
        float k = Mathf.Pow(Mathf.Clamp01(t), Mathf.Max(curveExponent, 0.01f));
        return new Vector3(
            bladeTipOffset.x * k,
            Mathf.Lerp(bladeStart, bladeEnd, t) + bladeTipOffset.y * k,
            bladeTipOffset.z * k);
    }

    /// <summary>某个原始体积中心（src 局部 Y）落在第几段。</summary>
    private int OwnerSegmentOf(float localY, int count)
    {
        float span = bladeEnd - bladeStart;
        float t = Mathf.Abs(span) > 1e-5f ? (localY - bladeStart) / span : 0f;
        int index = Mathf.FloorToInt(t * count);
        return Mathf.Clamp(index, 0, count - 1);
    }
}
