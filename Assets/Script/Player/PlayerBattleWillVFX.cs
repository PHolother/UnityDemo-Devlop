using System;
using UnityEngine;
using Script.Base.BattleAttribute;

/// <summary>
/// 战意满层特效控制器（WYnightDemo）— 战意 ≥100% 时在玩家身上循环播放「蓄力」特效（Light 档），
/// 达到 ≥200% 时用 Ice 档整体替换 Light 档（不叠加）。跌破阈值时不硬切：当前特效再保留
/// dropLinger 秒（期间可把 scale 收敛到 0，做出「被消耗掉」的过渡）后再消失；
/// 200%→仍 ≥100% 时按 restoreLowerTierOnDrop 决定过渡完是否回落到 Light 档。
///
/// 素材：Assets/Artwork/Reshaped/Prefabs/BattleWill_Casting_Light.prefab /
///       BattleWill_Casting_Ice.prefab（原 Spell Pack Casting_Light / Casting_Ice 的副本，
///       已删除根上的 CreateProjectile，因此永远只有蓄力、不会发射/爆炸）。
/// 挂载：场景里的 BattleWillVFX 空物体（玩家根直系子物体，缩放 1）。
///
/// 大小：Light / Ice 各一个「整体倍率」（lightScale / iceScale），另外每个粒子系统还能单独再乘一个倍率
///       （lightSystems / iceSystems 里的 scale）。最终大小 = 档位整体倍率 × 该系统倍率。
/// ⚠两个副本里所有粒子系统的 scalingMode 都是 Local(1)：Local 只认【该粒子系统自己 transform 的 localScale】，
///   缩放父节点（实例根）对它完全无效 —— 这正是旧版把 scale 写在实例根上却怎么调都没反应的原因。
///   所以现在把倍率直接写进每个粒子系统自己的 transform（Local 与 Hierarchy 两种模式都成立），
///   实例根恒为 1，避免 Hierarchy 模式下父子重复相乘；只有 Shape 模式会被临时改成 Local（它本来就不认自身缩放）。
///
/// 数据来源：BattleWill.OnWillChanged 只传增量、没有阈值穿越事件，故此处每帧轮询
/// BattleWill.GetCurrentWill()（不改 BattleWill.cs，也不在战斗链路里插调用）。
/// 安全：本组件任何异常只 Debug.LogWarning，绝不影响战斗（战意/UI/卡肉/音效照旧）。
/// </summary>
public class PlayerBattleWillVFX : MonoBehaviour
{
    /// <summary>特效档位（数值大小即优先级：Ice 覆盖 Light，None=无）。</summary>
    private enum Tier { None = 0, Light = 1, Ice = 2 }

    /// <summary>单个粒子系统的开关与单独大小（按名字匹配 prefab 里的子物体名；名字由 OnValidate 自动填好）。</summary>
    [Serializable]
    public class SystemFilter
    {
        [Tooltip("粒子系统名（prefab 子物体名），由脚本自动填，不用手改")]
        public string name;
        [Tooltip("取消勾选 = 这个系统不出现（要隐藏请用这个，而不是把 Scale 拖到 0）")]
        public bool on = true;
        [Tooltip("这个系统自己的大小倍率：最终大小 = 档位整体倍率 × 这个值。1 = prefab 原始大小，0 = 看不见，>1 = 更大")]
        [Range(0f, 5f)] public float scale = 1f;

        public SystemFilter() { }
        public SystemFilter(string n, bool o, float s) { name = n; on = o; scale = s; }
    }

    [Header("战意来源")]
    [Tooltip("战意组件。留空则自动到 transform.root 的层级里找 BattleWill（玩家下的 BattleAttributes）")]
    [SerializeField] private BattleWill battleWill;

    [Header("特效预制体（Reshaped 副本）")]
    [Tooltip("100% 档：BattleWill_Casting_Light（纯蓄力，无投射物）")]
    [SerializeField] private GameObject lightPrefab;
    [Tooltip("200% 档：BattleWill_Casting_Ice（替换 Light，不叠加；纯蓄力，无投射物）")]
    [SerializeField] private GameObject icePrefab;

    [Header("位置")]
    [Tooltip("特效父节点（挂点）。留空 = 本物体（BattleWillVFX，玩家根直系子物体、缩放 1）")]
    [SerializeField] private Transform anchor;
    [Tooltip("相对 anchor 的局部偏移（米）")]
    [SerializeField] private Vector3 offset = Vector3.zero;

    [Header("大小 — 整体（按档位）")]
    [Tooltip("Light 档（100%）整体大小倍率：1 = prefab 原始大小。这一档「所有」粒子系统统一乘它，运行中可随时改，立即生效")]
    [Range(0f, 5f)] [SerializeField] private float lightScale = 1f;
    [Tooltip("Ice 档（200%）整体大小倍率：1 = prefab 原始大小。Ice 与 Light 的素材/时间轴都不同，所以两档分开调，运行中可随时改")]
    [Range(0f, 5f)] [SerializeField] private float iceScale = 1f;
    [Tooltip("Point Light 的照射范围 range 是否跟着整体大小一起缩放（keepPointLight 关掉时无意义）")]
    [SerializeField] private bool scalePointLightRange = true;

    [Header("粒子")]
    [Tooltip("粒子模拟速度（遍历实例所有 ParticleSystem 设 main.simulationSpeed）。注意会同时改变蓄力脉冲速度与有效寿命（寿命÷速度）")]
    [SerializeField] private float simulationSpeed = 1f;
    [Tooltip("副本里 Point Light 子物体的开关（真实时动态光，注意 URP 附加光预算）")]
    [SerializeField] private bool keepPointLight = true;

    [Header("循环区间 — Light 档（100%）")]
    [Tooltip("Light 档循环起点：0=周期起点，1=周期终点，按各粒子系统自己的 lengthInSec 归一化（Light 副本=5s，0.3≈1.5s）")]
    [Range(0f, 1f)] [SerializeField] private float loopStart = 0f;
    [Tooltip("Light 档循环终点：0=周期起点，1=周期终点（默认 1=整周期）。Light 各系统 burst 最远到 0.56（2.8s）")]
    [Range(0f, 1f)] [SerializeField] private float loopEnd = 1f;

    [Header("循环区间 — Ice 档（200%）")]
    [Tooltip("Ice 档循环起点。⚠Ice 与 Light 时间轴不同：Ice 各系统 burst 最远只到 0.42（2.1s）——若沿用 Light 的 0.46~0.51（2.3~2.55s），Ice 一发都不会发射、完全看不见")]
    [Range(0f, 1f)] [SerializeField] private float iceLoopStart = 0f;
    [Tooltip("Ice 档循环终点。推荐 0~0.42（=0~2.1s，正好是 Ice 的全部发射段）→ 200% 档持续「开花」循环")]
    [Range(0f, 1f)] [SerializeField] private float iceLoopEnd = 0.42f;

    [Header("系统开关 & 单独大小 — Light 档（100%）")]
    [Tooltip("取消勾选 = 那个粒子系统就不出现，其余照常。Light 副本的 4 个系统： BattleWill_Casting_Light = 全挤在正中心、尺寸最大(1~2)、11 帧序列帧； Trails = 唯一带「拖尾(Trails)模块」、半径 0.33 球壳、每波 15~30 个； Raylight = 唯一用「垂直公告板」渲染、半径 0.30 球壳； Glow = 半径 0.50 球壳的柔和光点、寿命 3~6 秒。每项的 Scale = 这个系统自己的大小倍率（再乘上面的 Light 整体大小倍率）")]
    [SerializeField] private SystemFilter[] lightSystems = new SystemFilter[0];

    [Header("系统开关 & 单独大小 — Ice 档（200%）")]
    [Tooltip("取消勾选 = 那个粒子系统就不出现。Ice 副本的 5 个系统： BattleWill_Casting_Ice = 根系统、Snow 1 横条贴图、半径 1.11； Snow = 半径 1.11 的圆点小雪片； Sphere = 唯一带「拖尾」模块、半径 0.50； Glow = 全片只有 1 个、尺寸 0~5 的大光晕； Ice = 宽条贴图 Spell 1、尺寸 0.5~1.0、随机自转。每项的 Scale = 这个系统自己的大小倍率（再乘上面的 Ice 整体大小倍率）")]
    [SerializeField] private SystemFilter[] iceSystems = new SystemFilter[0];

    // 老存档迁移标记：加「每个系统单独大小」之前表里没有 scale 字段（反序列化后是 0），补成 1，只做一次。
    [SerializeField, HideInInspector] private int sizeMigration = 0;

    [Header("100% 档开关")]
    [Tooltip("是否生成 100% 档（Light：贴在身体中间的蓄力光效）。" +
             "2026-10-18 改版起关闭 —— 100% 档改由白色动作残影表现（见 PlayerWillGhostTrail），" +
             "勾回即恢复原来的身体中间光效（200% 档 Ice 不受影响）")]
    [SerializeField] private bool lightTierEnabled = false;

    [Header("触发线")]
    [Tooltip("100% 档触发线（战意 ≥ 此值 → Light）")]
    [SerializeField] private float threshold100 = 100f;
    [Tooltip("200% 档触发线（战意 ≥ 此值 → Ice 替换 Light）")]
    [SerializeField] private float threshold200 = 200f;

    [Header("消耗过渡（跌破阈值）")]
    [Tooltip("跌破后当前特效再保留的时长（秒）：做出「被消耗掉」的过渡，不硬切")]
    [SerializeField] private float dropLinger = 0.5f;
    [Tooltip("过渡期间把旧特效 localScale 线性收敛到 0（纯 transform，不碰粒子曲线）")]
    [SerializeField] private bool consumeShrink = true;
    [Tooltip("200%→仍 ≥100% 时：Ice 过渡完后是否回落到 Light（false = 只消失，什么都不生成）")]
    [SerializeField] private bool restoreLowerTierOnDrop = true;

    [Header("生命周期")]
    [Tooltip("组件或物体被禁用时，停掉当前特效与待处理过渡")]
    [SerializeField] private bool stopOnDisable = true;

    // ---- 运行时 ----
    private GameObject instance;                 // 当前特效实例
    private ParticleSystem[] instanceSystems;   // 实例内所有粒子系统（缓存，避免每帧查找）
    private Light[] instanceLights;             // 实例内所有 Light（Point Light 开关）
    private Tier current = Tier.None;           // 当前实例的档位
    private bool hasPending;                    // 是否处于「降级过渡」中
    private Tier pending;                       // 过渡结束后的目标档位
    private float pendingSince;                 // 过渡开始时刻（Time.time）
    private float shrinkFactor = 1f;            // 当前收敛系数（1=原始大小）
    private float appliedTierScale = float.NaN; // 已套用的档位整体缩放
    private float appliedSpeed = float.NaN;     // 已套用的模拟速度
    private bool appliedKeepLight;              // 已套用的点光开关
    private bool appliedLightRange;             // 已套用的「点光 range 跟随缩放」开关
    private float[] appliedSysScale;            // 已套用的各系统单独倍率（每帧比对，改了立刻重算）
    private bool visualsApplied;
    private bool warnedNoWill;
    private float[] sysOrigDuration;                 // 各 PS 原始周期长度（裁剪基准，Spawn 时缓存）
    private ParticleSystem.Burst[][] sysOrigBursts;  // 各 PS 原始 burst 列表（Spawn 时缓存）
    private Vector3[] sysOrigScale;                  // 各 PS 原始 localScale（大小基准，Spawn 时缓存）
    private float[] lightOrigRange;                  // 各 Light 原始 range（大小基准，Spawn 时缓存）
    private float appliedLoopStart = float.NaN;      // 已套用的循环起点
    private float appliedLoopEnd = float.NaN;        // 已套用的循环终点
    private bool[] appliedFilterOn;                  // 已套用的各系统显示开关（每帧比对，改了立刻重算）

    private void Update()
    {
        try
        {
            if (battleWill == null)
            {
                battleWill = ResolveBattleWill();
                if (battleWill == null)
                {
                    if (!warnedNoWill) { warnedNoWill = true; Debug.LogWarning("[PlayerBattleWillVFX] 未找到 BattleWill，战意特效待机中。"); }
                    return;
                }
            }

            float w = battleWill.GetCurrentWill();
            // 100% 档可整档关闭（2026-10-18：身体中间的 Light 光效换成白色残影）
            Tier desired = w >= threshold200 ? Tier.Ice
                         : (lightTierEnabled && w >= threshold100) ? Tier.Light
                         : Tier.None;

            if (desired > current)
            {
                // 升级：立即切换（None → Light；Light → Ice），清空待处理过渡
                ClearPending();
                SwitchTo(desired);
                // 战意激活音：100%/200% 同一条音效，200% 升调（§一.C.6）
                var willAudio = Script.Audio.AudioManager.Get();
                if (willAudio != null) willAudio.PlayWillActivate(desired == Tier.Ice ? 2 : 1);
            }
            else if (desired == current)
            {
                // 保持：清空过渡，并把可能已被收敛的 scale 恢复
                ClearPending();
                if (LoopWindowDirty() || FilterDirty())
                {
                    ApplyVisuals();
                    ApplySystemFilter();
                    ApplyLoopWindow();
                    RestartSystems();
                }
                else if (VisualsDirty()) ApplyVisuals();
            }
            else
            {
                // 降级：延迟 dropLinger，期间做「被消耗掉」的过渡
                if (!hasPending || pending != desired)
                {
                    pending = desired;
                    hasPending = true;
                    pendingSince = Time.time;
                }

                float k = dropLinger <= 0f ? 1f : Mathf.Clamp01((Time.time - pendingSince) / dropLinger);
                if (consumeShrink) ApplyShrink(1f - k);

                if (k >= 1f)
                {
                    Tier target = desired;
                    StopCurrent();       // 含 StopEmittingAndClear + Destroy
                    ClearPending();
                    if (restoreLowerTierOnDrop && lightTierEnabled && target == Tier.Light) SwitchTo(Tier.Light);
                }
            }
        }
        catch (Exception e)
        {
            // 红线：任何异常只丢特效并写警告，绝不影响战斗
            Debug.LogWarning("[PlayerBattleWillVFX] 战意特效更新失败（已忽略）：" + e.Message);
            ClearPending();
        }
    }

    private void OnDisable()
    {
        if (!stopOnDisable) return;
        try { ClearPending(); StopCurrent(); }
        catch (Exception e) { Debug.LogWarning("[PlayerBattleWillVFX] 停用清理失败（已忽略）：" + e.Message); }
    }

    /// <summary>找到战意组件：先用 Inspector 引用，否则到玩家根层级里找（含隐藏子物体）。</summary>
    private BattleWill ResolveBattleWill()
    {
        try
        {
            if (battleWill != null) return battleWill;
            Transform root = transform.root;
            if (root != null) battleWill = root.GetComponentInChildren<BattleWill>(true);
            if (battleWill == null) battleWill = GetComponentInParent<BattleWill>(true);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[PlayerBattleWillVFX] 查找 BattleWill 失败（已忽略）：" + e.Message);
        }
        return battleWill;
    }

    /// <summary>切到指定档位：先停旧实例，再按档位生成（prefab 为空则不生成，current 保持 None 以便下帧重试）。</summary>
    private void SwitchTo(Tier tier)
    {
        StopCurrent();
        if (tier == Tier.Light && !lightTierEnabled) { current = Tier.None; return; } // 100% 档整档关闭
        current = tier;   // 先定档位：Spawn 内的 ApplyLoopWindow 才知道该用 Light 还是 Ice 的循环区间
        if (tier == Tier.Light) Spawn(lightPrefab);
        else if (tier == Tier.Ice) Spawn(icePrefab);
        if (instance == null) current = Tier.None;
    }

    /// <summary>生成特效实例：挂到 anchor 下，套用 offset / 整体缩放 / 模拟速度 / 点光开关。</summary>
    private void Spawn(GameObject prefab)
    {
        if (prefab == null) return;

        Transform parent = anchor != null ? anchor : transform;
        GameObject go = Instantiate(prefab, parent);
        go.name = prefab.name + "(BattleWill)";
        go.transform.localPosition = offset;
        go.transform.localRotation = Quaternion.identity;
        go.transform.localScale = Vector3.one;   // 根恒为 1：倍率全部写在各粒子系统自己的 transform 上（见 ApplyScale）

        instance = go;
        instanceSystems = go.GetComponentsInChildren<ParticleSystem>(true);
        instanceLights = go.GetComponentsInChildren<Light>(true);
        CacheBaselineData();
        visualsApplied = false;
        shrinkFactor = 1f;
        ApplyVisuals();
        ApplySystemFilter();  // 先定「哪些系统显示」，ApplyLoopWindow 才知道要跳过谁
        ApplyLoopWindow();
        RestartSystems();   // 从裁剪后的周期起点干净重开
    }

    /// <summary>停掉并销毁当前实例（先 StopEmittingAndClear 再销毁，避免残留粒子跨循环）。</summary>
    private void StopCurrent()
    {
        if (instance != null)
        {
            if (instanceSystems != null)
            {
                for (int i = 0; i < instanceSystems.Length; i++)
                {
                    ParticleSystem ps = instanceSystems[i];
                    if (ps != null) ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                }
            }
            if (Application.isPlaying) Destroy(instance);
            else DestroyImmediate(instance);
        }
        instance = null;
        instanceSystems = null;
        instanceLights = null;
        sysOrigDuration = null;
        sysOrigBursts = null;
        sysOrigScale = null;
        lightOrigRange = null;
        appliedFilterOn = null;
        appliedSysScale = null;
        current = Tier.None;
        shrinkFactor = 1f;
        visualsApplied = false;
    }

    /// <summary>视觉参数是否与 Inspector 当前值不一致（含被收敛过的 scale 需要恢复）。</summary>
    private bool VisualsDirty()
    {
        return !visualsApplied
            || appliedTierScale != ActiveTierScale
            || appliedSpeed != simulationSpeed
            || appliedKeepLight != keepPointLight
            || appliedLightRange != scalePointLightRange
            || shrinkFactor != 1f
            || SysScaleDirty();
    }

    /// <summary>套用全部视觉参数：大小 + 模拟速度 + 点光开关（并恢复收敛）。</summary>
    private void ApplyVisuals()
    {
        if (instance == null) return;
        shrinkFactor = 1f;
        ApplyScale(1f);
        if (instanceSystems != null)
        {
            for (int i = 0; i < instanceSystems.Length; i++)
            {
                if (instanceSystems[i] == null) continue;
                ParticleSystem.MainModule main = instanceSystems[i].main;
                main.simulationSpeed = simulationSpeed;
            }
        }
        if (instanceLights != null)
        {
            for (int i = 0; i < instanceLights.Length; i++)
            {
                if (instanceLights[i] != null) instanceLights[i].enabled = keepPointLight;
            }
        }
        appliedSpeed = simulationSpeed;
        appliedKeepLight = keepPointLight;
        appliedLightRange = scalePointLightRange;
        visualsApplied = true;
    }

    /// <summary>当前档位的整体大小倍率（Light / Ice 各一个）。current 为 None 时按 Light 处理，无所谓。</summary>
    private float ActiveTierScale { get { return current == Tier.Ice ? iceScale : lightScale; } }

    /// <summary>
    /// 套用大小：把「档位整体倍率 × 该系统自己的倍率 × 消耗收缩系数」写进【每个粒子系统自己】
    /// 的 transform.localScale（基准 = prefab 里的原始 localScale）。
    /// 为什么不用实例根的 localScale：两个副本里所有粒子系统的 scalingMode 都是 Local(1)，
    /// Local 只认「该粒子系统自己 transform 的 localScale」，缩放父节点（实例根）对子物体完全无效 ——
    /// 这就是旧版 scale 写在实例根上、怎么调都没反应的原因。写到各自 transform 上则 Local / Hierarchy 都成立。
    /// 纯 transform 操作，不碰任何粒子曲线与渐变，也不会改到 prefab 资产。
    /// </summary>
    private void ApplyScale(float shrink)
    {
        if (instance == null) return;
        float k = Mathf.Max(0f, shrink) * ActiveTierScale;
        instance.transform.localScale = Vector3.one;   // 根恒为 1，避免 Hierarchy 模式与子物体重复相乘

        if (instanceSystems != null)
        {
            if (appliedSysScale == null || appliedSysScale.Length != instanceSystems.Length)
                appliedSysScale = new float[instanceSystems.Length];

            for (int i = 0; i < instanceSystems.Length; i++)
            {
                ParticleSystem ps = instanceSystems[i];
                if (ps == null) { appliedSysScale[i] = 1f; continue; }

                // 只有 Shape 模式会无视自身 transform 的缩放（它用 Shape 引用物体的缩放）；
                // 真的遇到才改掉，Local / Hierarchy 一律不动，免得改变 prefab 原本的缩放语义。
                ParticleSystem.MainModule main = ps.main;
                if (main.scalingMode == ParticleSystemScalingMode.Shape)
                    main.scalingMode = ParticleSystemScalingMode.Local;

                float sysScale = ResolveFilterScale(ps.transform.name);
                appliedSysScale[i] = sysScale;
                Vector3 orig = (sysOrigScale != null && i < sysOrigScale.Length) ? sysOrigScale[i] : Vector3.one;
                ps.transform.localScale = orig * (k * sysScale);
            }
        }

        // 点光：range 跟着一起缩放，否则特效放大/缩小后光照范围对不上
        if (instanceLights != null && scalePointLightRange)
        {
            for (int i = 0; i < instanceLights.Length; i++)
            {
                Light lt = instanceLights[i];
                if (lt == null) continue;
                float orig = (lightOrigRange != null && i < lightOrigRange.Length) ? lightOrigRange[i] : lt.range;
                lt.range = orig * k;
            }
        }

        appliedTierScale = ActiveTierScale;
    }

    /// <summary>消耗过渡：把所有粒子系统一起收敛到 f 倍（纯 transform，不碰粒子曲线）。</summary>
    private void ApplyShrink(float f)
    {
        shrinkFactor = Mathf.Clamp01(f);
        ApplyScale(shrinkFactor);
    }

    /// <summary>
    /// 缓存原始基准（只读一次）：各 PS 的周期长度 / burst 列表（循环区间裁剪基准）与 localScale（大小基准）、各 Light 的 range。
    /// </summary>
    private void CacheBaselineData()
    {
        int n = instanceSystems != null ? instanceSystems.Length : 0;
        sysOrigDuration = new float[n];
        sysOrigBursts = new ParticleSystem.Burst[n][];
        sysOrigScale = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            ParticleSystem ps = instanceSystems[i];
            if (ps == null) { sysOrigScale[i] = Vector3.one; continue; }
            sysOrigDuration[i] = ps.main.duration;
            sysOrigScale[i] = ps.transform.localScale;   // 复制 prefab 原始大小作为倍率基准
            ParticleSystem.EmissionModule em = ps.emission;
            int bc = em.burstCount;
            ParticleSystem.Burst[] arr = new ParticleSystem.Burst[bc];
            for (int b = 0; b < bc; b++) arr[b] = em.GetBurst(b);
            sysOrigBursts[i] = arr;
        }

        int ln = instanceLights != null ? instanceLights.Length : 0;
        lightOrigRange = new float[ln];
        for (int i = 0; i < ln; i++)
            lightOrigRange[i] = instanceLights[i] != null ? instanceLights[i].range : 0f;
    }

    /// <summary>当前档位生效的循环区间起点（Light / Ice 各自一套，因为两个 prefab 的时间轴不同）。</summary>
    private float ActiveLoopStart { get { return current == Tier.Ice ? iceLoopStart : loopStart; } }

    /// <summary>当前档位生效的循环区间终点。</summary>
    private float ActiveLoopEnd { get { return current == Tier.Ice ? iceLoopEnd : loopEnd; } }

    /// <summary>循环区间是否被 Inspector 改过（每帧比对，改了就立刻重算并重启）。</summary>
    private bool LoopWindowDirty()
    {
        return appliedLoopStart != ActiveLoopStart || appliedLoopEnd != ActiveLoopEnd;
    }

    /// <summary>当前档位的系统开关表（Light / Ice 各一套）。</summary>
    private SystemFilter[] ActiveFilterTable()
    {
        return current == Tier.Ice ? iceSystems : lightSystems;
    }

    /// <summary>
    /// 系统名比较键：实例根物体在 Spawn 时会被改名成 "xxx(BattleWill)"，
    /// 而开关表里的名字来自 prefab（"xxx"），所以两边都去掉括号尾巴再比。
    /// </summary>
    private static string FilterKey(string n)
    {
        if (string.IsNullOrEmpty(n)) return "";
        int k = n.IndexOf('(');
        return k > 0 ? n.Substring(0, k) : n;
    }

    /// <summary>系统名 → 是否显示。开关表里没列到的名字默认显示。</summary>
    private bool ResolveFilterOn(string sysName)
    {
        SystemFilter[] t = ActiveFilterTable();
        if (t == null) return true;
        string key = FilterKey(sysName);
        for (int i = 0; i < t.Length; i++)
            if (t[i] != null && string.Equals(FilterKey(t[i].name), key, StringComparison.Ordinal)) return t[i].on;
        return true;
    }

    /// <summary>系统名 → 该系统自己的大小倍率。开关表里没列到的名字默认 1（原始大小）。</summary>
    private float ResolveFilterScale(string sysName)
    {
        SystemFilter[] t = ActiveFilterTable();
        if (t == null) return 1f;
        string key = FilterKey(sysName);
        for (int i = 0; i < t.Length; i++)
        {
            if (t[i] != null && string.Equals(FilterKey(t[i].name), key, StringComparison.Ordinal))
                return t[i].scale > 0f ? t[i].scale : 1f;
        }
        return 1f;
    }

    /// <summary>按开关表启用/停用实例上的各粒子系统（关掉的立刻清空粒子并停止发射）。</summary>
    private void ApplySystemFilter()
    {
        if (instanceSystems == null) return;
        if (appliedFilterOn == null || appliedFilterOn.Length != instanceSystems.Length)
            appliedFilterOn = new bool[instanceSystems.Length];

        int onCount = 0;
        for (int i = 0; i < instanceSystems.Length; i++)
        {
            ParticleSystem ps = instanceSystems[i];
            if (ps == null) { appliedFilterOn[i] = false; continue; }

            bool on = ResolveFilterOn(ps.transform.name);
            appliedFilterOn[i] = on;

            ParticleSystem.EmissionModule em = ps.emission;
            em.enabled = on;
            if (on) onCount++;
            else
            {
                em.SetBursts(new ParticleSystem.Burst[0]);
                ps.Clear(false);
            }
        }

        if (instanceSystems.Length > 0 && onCount == 0)
            Debug.LogWarning("[PlayerBattleWillVFX] " + (current == Tier.Ice ? "Ice(200%)" : "Light(100%)")
                + " 档的所有粒子系统都被关掉了，这一档会完全看不见 —— 至少勾回一个。");
    }

    /// <summary>开关表是否被 Inspector 改过（改了就立刻重算并重启）。</summary>
    private bool FilterDirty()
    {
        if (instanceSystems == null) return false;
        if (appliedFilterOn == null || appliedFilterOn.Length != instanceSystems.Length) return true;
        for (int i = 0; i < instanceSystems.Length; i++)
        {
            if (instanceSystems[i] == null) continue;
            if (ResolveFilterOn(instanceSystems[i].transform.name) != appliedFilterOn[i]) return true;
        }
        return false;
    }

    /// <summary>各系统「单独大小倍率」是否被 Inspector 改过（改了就立刻重算）。</summary>
    private bool SysScaleDirty()
    {
        if (instanceSystems == null) return false;
        if (appliedSysScale == null || appliedSysScale.Length != instanceSystems.Length) return true;
        for (int i = 0; i < instanceSystems.Length; i++)
        {
            if (instanceSystems[i] == null) continue;
            if (!Mathf.Approximately(ResolveFilterScale(instanceSystems[i].transform.name), appliedSysScale[i])) return true;
        }
        return false;
    }

    /// <summary>编辑器里自动把开关表与 prefab 里的系统名同步（新增的补进来且默认勾上，已删的去掉，保留已有勾选）。</summary>
    private void OnValidate()
    {
        lightSystems = SyncFilterTable(lightPrefab, lightSystems);
        iceSystems = SyncFilterTable(icePrefab, iceSystems);
        MigrateSizeData();
    }

    /// <summary>老存档迁移：补 size 功能之前的表里没有 scale（反序列化后是 0），全部补成 1，只跑一次。</summary>
    private void MigrateSizeData()
    {
        if (sizeMigration >= 1) return;
        sizeMigration = 1;
        SetAllScalesToOne(lightSystems);
        SetAllScalesToOne(iceSystems);
    }

    private static void SetAllScalesToOne(SystemFilter[] t)
    {
        if (t == null) return;
        for (int i = 0; i < t.Length; i++)
            if (t[i] != null && t[i].scale <= 0f) t[i].scale = 1f;
    }

    private static SystemFilter[] SyncFilterTable(GameObject prefab, SystemFilter[] table)
    {
        if (prefab == null) return table;
        ParticleSystem[] sys = prefab.GetComponentsInChildren<ParticleSystem>(true);
        if (table == null) table = new SystemFilter[0];

        bool same = table.Length == sys.Length;
        if (same)
        {
            for (int i = 0; i < sys.Length; i++)
            {
                if (table[i] == null || FilterKey(table[i].name) != FilterKey(sys[i].transform.name)) { same = false; break; }
            }
        }
        if (same) return table;

        SystemFilter[] next = new SystemFilter[sys.Length];
        for (int i = 0; i < sys.Length; i++)
        {
            bool on = true;
            float sc = 1f;
            for (int q = 0; q < table.Length; q++)
            {
                if (table[q] != null && FilterKey(table[q].name) == FilterKey(sys[i].transform.name))
                {
                    on = table[q].on;
                    sc = table[q].scale > 0f ? table[q].scale : 1f;
                    break;
                }
            }
            next[i] = new SystemFilter(FilterKey(sys[i].transform.name), on, sc);
        }
        return next;
    }

    /// <summary>
    /// 把每个粒子系统的周期裁剪成 [loopStart, loopEnd] 并只循环这一段：
    ///   1) main.lengthInSec 改成「区间长度」——原周期 5s、区间 0~0.3 → 新周期 1.5s；
    ///   2) burst 时间整体平移 -区间起点，落在区间外的 burst 丢弃；
    ///      带重复的 burst（cycles/interval，如 root 的 8×0.2s）先展开成逐个 burst 再筛。
    /// 只写 duration（float）与 burst（struct 列表，count 曲线原样透传），
    /// 完全不碰 ColorOverLifetime / SizeOverLifetime 等粒子曲线与渐变，也不会改到 prefab 资产。
    /// 注意：区间起点 &gt; 0 时，裁剪段内不会带入「起点之前出生、此刻还活着」的老粒子
    /// （只保留区间内 burst 新生的粒子）；起点 = 0 时与原表现完全一致。
    /// </summary>
    private void ApplyLoopWindow()
    {
        if (instanceSystems == null) return;

        // Unity 不允许在「播放中」改 main.duration：
        //   Setting the duration while system is still playing is not supported.
        // Spawn() 里 Instantiate 出来的系统是 playOnAwake、已经在播，滑块改动时也在播。
        // ApplyLoopWindow 的两个调用点（Spawn 264 / 保持分支 175）后面都紧跟 RestartSystems()，
        // 所以这里先整体停下、写完再重开：表现完全一致，只是把这条报错消掉。
        for (int i = 0; i < instanceSystems.Length; i++)
        {
            ParticleSystem ps0 = instanceSystems[i];
            if (ps0 != null && ps0.isPlaying) ps0.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
        }

        // 滑块拖反也无所谓：小的当起点、大的当终点
        float ls = ActiveLoopStart;
        float le = ActiveLoopEnd;
        float s01 = Mathf.Clamp01(Mathf.Min(ls, le));
        float e01 = Mathf.Clamp01(Mathf.Max(ls, le));
        int totalOrig = 0;
        int totalKept = 0;

        for (int i = 0; i < instanceSystems.Length; i++)
        {
            ParticleSystem ps = instanceSystems[i];
            if (ps == null) continue;
            // 被「只显示哪些系统」关掉的：不参与 burst 裁剪，也不进「区间内没有发射点」的自检统计
            if (!ps.emission.enabled) continue;

            float dur = (sysOrigDuration != null && i < sysOrigDuration.Length) ? sysOrigDuration[i] : ps.main.duration;
            if (dur <= 0.0001f) continue;

            float s = s01 * dur;
            float e = e01 * dur;
            if (e - s < 0.01f) e = Mathf.Min(dur, s + 0.01f);   // 区间过窄时给一个最小窗口
            if (e - s < 0.0001f) continue;

            ParticleSystem.MainModule main = ps.main;
            main.duration = e - s;

            ParticleSystem.Burst[] orig = (sysOrigBursts != null && i < sysOrigBursts.Length) ? sysOrigBursts[i] : null;
            if (orig == null) continue;
            totalOrig += orig.Length;

            // 关键坑：emission.SetBursts 最多只接受 8 条 burst 条目，超出的会被【静默截断】。
            // 所以绝不能把 cycles 展开成一条条 burst（Trails 是 15 次重复，展开后会被砍到 8 次、丢发射）。
            // 正确做法：保持「1 条 burst + cycleCount/repeatInterval」的原始结构，
            // 只把重复序列裁剪到区间内 —— 取区间内第一个/最后一个重复下标，压缩成一条 burst。
            const float eps = 0.0001f;
            var kept = new System.Collections.Generic.List<ParticleSystem.Burst>();
            for (int b = 0; b < orig.Length; b++)
            {
                ParticleSystem.Burst bu = orig[b];
                float iv = bu.repeatInterval;
                int kMin, kMax;
                if (iv <= eps)
                {
                    // 无重复：整体要么在区间内、要么丢弃
                    kMin = (bu.time >= s - eps && bu.time < e - eps) ? 0 : 1;
                    kMax = 0;
                }
                else
                {
                    int cycles = Mathf.Max(1, bu.cycleCount);
                    kMin = Mathf.Max(0, Mathf.CeilToInt((s - bu.time) / iv - eps));
                    kMax = Mathf.Min(cycles - 1, Mathf.FloorToInt((e - eps - bu.time) / iv + eps));
                    kMax = Mathf.Min(kMax, Mathf.FloorToInt((dur - bu.time) / iv + eps)); // 不越过原始周期
                }
                if (kMin > kMax) continue;   // 该 burst 的重复序列完全落在区间外

                float firstT = bu.time + kMin * (iv > eps ? iv : 0f);
                ParticleSystem.Burst nb = new ParticleSystem.Burst(firstT - s, bu.count, kMax - kMin + 1, iv > eps ? iv : 0f);
                nb.probability = bu.probability;
                kept.Add(nb);
            }
            ParticleSystem.EmissionModule em = ps.emission;
            em.SetBursts(kept.ToArray());
            totalKept += kept.Count;
        }

        appliedLoopStart = ls;
        appliedLoopEnd = le;

        // 自检：区间内一发 burst 都没有 → 该档特效会完全看不见
        // （这就是「200% 用 Light 的区间 → Ice 完全不出现」的症状，直接报出来免得再查一遍）
        if (totalOrig > 0 && totalKept == 0)
        {
            Debug.LogWarning("[PlayerBattleWillVFX] " + (current == Tier.Ice ? "Ice(200%)" : "Light(100%)")
                + " 档的循环区间 " + s01.ToString("F2") + "~" + e01.ToString("F2") + "（"
                + (s01 * 5f).ToString("F2") + "~" + (e01 * 5f).ToString("F2") + "s 附近）内没有任何 burst 发射点，"
                + "该档特效会完全看不见 —— 请调整这一档的循环区间。");
        }
    }

    /// <summary>把实例里所有粒子系统从头重启（裁剪区间变化后立刻能看到新循环）。</summary>
    private void RestartSystems()
    {
        if (instanceSystems == null) return;
        for (int i = 0; i < instanceSystems.Length; i++)
        {
            ParticleSystem ps = instanceSystems[i];
            if (ps == null) continue;
            ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
            ps.Play(false);
        }
    }

    private void ClearPending()
    {
        hasPending = false;
        pending = Tier.None;
    }
}
