using UnityEngine;
using Script.Base.Hitbox;

/// <summary>
/// 玩家命中特效生成器 — 命中瞬间在接触点同时生成两种特效：
///   1. 攻击溅射粒子（HitSprayParticles：小、圆、多的火花喷溅，主轴垂直玩家-目标连线、
///      向玩家侧偏 sprayTiltToPlayer 度，避开玩家刀气烟团）
///   2. 攻击十字亮光（HitCrossFlash：横臂极长、竖臂较短，随机斜角；
///      前 0.2s 从中心延展淡入，后 0.2s 收缩淡出）
///
/// 寿命：sprayLifetime / crossLifetime 绝对秒配置（默认各 0.4s），到期整体销毁。
///
/// 事件来源：Start 里对玩家层级内的 HitboxController.OnHitAtPoint 代码 AddListener
/// （Vector3 参数无法做 Inspector 持久绑定，故不走 UnityEvent 序列化）。
/// attacker 过滤：只对"自己发起的攻击"出命中特效。
/// </summary>
public class PlayerHitVFX : MonoBehaviour
{
    [Header("特效预制体（Artwork/Reshaped）")]
    [Tooltip("攻击溅射粒子（小圆多火花）")]
    [SerializeField] private GameObject sprayPrefab;
    /// <summary>喷溅预制体引用（绝招等外部系统直接生成命中火花用）。</summary>
    public UnityEngine.GameObject SprayPrefabRef => sprayPrefab;
    [Tooltip("攻击十字亮光（横长竖短，随机斜角）")]
    [SerializeField] private GameObject crossPrefab;

    [Header("十字亮光")]
    [Tooltip("十字亮光生成基准（玩家刀尖标记空物体，如 BladeEdgeMark）。命中瞬间取其位置快照，十字固定不动。留空则退回接触点")]
    [SerializeField] private Transform crossAnchor;

    [Header("寿命（秒）")]
    [Tooltip("溅射粒子存在时长（秒）。粒子在此时间内飞散消散，到期整体销毁")]
    [SerializeField] private float sprayLifetime = 0.6f;

    [Tooltip("十字亮光存在时长（秒）。前半程从中心延展淡入、后半程收缩淡出")]
    [SerializeField] private float crossLifetime = 0.15f;
    [Tooltip("顿帧时长来源（留空自动找同物体 CombatHandler；当前仅作参考，寿命用上面的绝对值）")]
    [SerializeField] private CombatHandler combatHandler;

    [Header("颜色主题")]
    [Tooltip("true=血红喷溅，false=火花双色")]
    [SerializeField] private bool useBloodColor = false;
    [Tooltip("火花主色：非常红、只带一点橙（每粒随机取 A/B 之一）")]
    [SerializeField] private Color sparkColorA = new Color(1f, 0.12f, 0f, 1f);
    [Tooltip("火花副色：非常橙、只带一点红")]
    [SerializeField] private Color sparkColorB = new Color(1f, 0.6f, 0f, 1f);
    [Tooltip("血红颜色（useBloodColor=true 时生效）")]
    [SerializeField] private Color bloodColor = new Color(0.75f, 0.05f, 0.05f, 1f);
    [Tooltip("十字亮光专用颜色（当前十字暂时下线，字段保留）")]
    [SerializeField] private Color crossColor = new Color(1f, 0.9f, 0.25f, 1f);
    [Tooltip("颜色强度（0~1，作用为粒子 startColor 乘色的 alpha 基准）")]
    [Range(0f, 1f)] public float colorIntensity = 1f;

    [Header("喷溅方向")]
    [Tooltip("喷溅主轴与\"垂直于玩家-目标连线\"方向的夹角（度），向玩家一侧偏")]
    [Range(0f, 90f)] [SerializeField] private float sprayTiltToPlayer = 30f;

    private void Start()
    {
        if (combatHandler == null) combatHandler = GetComponent<CombatHandler>();

        // 玩家层级内的 HitboxController（武器 hitbox）——代码订阅带接触点的事件
        HitboxController[] hitboxes = GetComponentsInChildren<HitboxController>(true);
        foreach (HitboxController hb in hitboxes)
        {
            hb.OnHitAtPoint += HandleHitAtPoint;
        }
    }

    /// <summary>
    /// OnHitAtPoint 回调（物理阶段触发）：同步生成。
    /// 此刻武器 transform 是"上次动画评估后的位置"——即视觉接触瞬间的刀尖位置，
    /// 快照后固定不动。不能延迟到 LateUpdate：那时武器已挥过接触点，十字会跟着刀跑。
    /// </summary>
    private void HandleHitAtPoint(GameObject attacker, GameObject battleAttribute, GameObject target, int damage, Vector3 point)
    {
        // 只对"自己发起的攻击"出命中特效（BOSS 命中玩家走受击侧特效，另做）
        if (attacker != gameObject) return;

        // 喷溅颜色：火花模式 = A/B 双色随机（模拟火花色散），血红模式 = 单色
        UnityEngine.ParticleSystem.MinMaxGradient sprayGradient = useBloodColor
            ? new UnityEngine.ParticleSystem.MinMaxGradient(bloodColor * colorIntensity)
            : new UnityEngine.ParticleSystem.MinMaxGradient(sparkColorA * colorIntensity, sparkColorB * colorIntensity);
        Color crossC = crossColor * colorIntensity;
        if (crossC.a <= 0.01f) crossC.a = 0.01f;

        // 六边形爆炸面：以刀尖为中心、法线朝玩家一侧（玩家看到六边形正脸）
        Vector3 planeN = Vector3.back; // 无目标时缺省朝向
        if (target != null)
        {
            Vector3 dirPB = target.transform.position - attacker.transform.position;
            dirPB.y = 0f;
            if (dirPB.sqrMagnitude > 0.0001f)
            {
                planeN = -dirPB.normalized; // 从 BOSS 指向玩家的水平方向
            }
        }

        if (sprayPrefab != null) Spawn(sprayPrefab, point, sprayGradient, sprayLifetime, planeN);
        if (crossPrefab != null)
        {
            // 十字基准：命中事件时刻的刀尖标记位置（视觉接触瞬间快照，之后固定——十字不可移动）
            Vector3 crossPos = crossAnchor != null ? crossAnchor.position : point;
            GameObject cross = Spawn(crossPrefab, crossPos, new UnityEngine.ParticleSystem.MinMaxGradient(crossC), crossLifetime, Vector3.down);
            cross.transform.localScale = Vector3.zero; // 首帧从零开始（协程下一帧才首次 tick）
            StartCoroutine(ScaleCross(cross, crossLifetime));
        }
    }

    /// <summary>
    /// 外部系统（大招等）生成命中火花：完整走颜色注入+六边形图案+上向抛物线（与普攻命中同款）。
    /// faceDir：六边形爆炸面法线（朝玩家一侧的水平方向）。
    /// </summary>
    public GameObject SpawnSparksAt(Vector3 point, Vector3 faceDir)
    {
        if (sprayPrefab == null) return null;
        UnityEngine.ParticleSystem.MinMaxGradient g = useBloodColor
            ? new UnityEngine.ParticleSystem.MinMaxGradient(bloodColor * colorIntensity)
            : new UnityEngine.ParticleSystem.MinMaxGradient(sparkColorA * colorIntensity, sparkColorB * colorIntensity);
        return Spawn(sprayPrefab, point, g, sprayLifetime, faceDir);
    }

    /// <summary>
    /// 生成单个特效并按时长硬销毁。
    /// 颜色以 MinMaxGradient 传入（支持双色随机），作用于所有粒子系统的 startColor（乘色）。
    /// planeN：六边形爆炸面法线（朝玩家一侧）。
    /// </summary>
    private GameObject Spawn(GameObject prefab, Vector3 point, UnityEngine.ParticleSystem.MinMaxGradient color, float life, Vector3 planeN)
    {
        GameObject go = Instantiate(prefab, point, Quaternion.identity, null);
        go.name = prefab.name + "(Hit)";

        ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>(true);
        foreach (ParticleSystem ps in systems)
        {
            if (ps.name == "FirePuff") continue; // 火团：固定橙微红，不吃火花配色
            ParticleSystem.MainModule main = ps.main;
            main.startColor = color;
        }

        // 火花模式：批内红/橙受控配比（50%±15%）+ 六边形方向重写
        if (!useBloodColor)
        {
            StartCoroutine(AssignSparkPattern(go, planeN, sparkColorA * colorIntensity, sparkColorB * colorIntensity));
        }

        Destroy(go, life);
        return go;
    }

    /// <summary>
    /// 批内火花图案重写（Instantiate 后等 1 帧，burst 粒子才生成）：
    /// 以刀尖为中心，在面向玩家的竖直平面（尖朝下的六边形）上径向炸开——
    ///   棱（六边形顶点，12 发）：正下 3 发×1.2 > 下侧 2+2 发×1.12 > 上侧 2+2 发×0.95 > 正上 1 发×0.85；
    ///   边（六条边中点，6 发）：每边 1 发，下方边 0.95、侧边 0.9、上方边 0.82；
    ///   散点（3 发）：限定在下半区随机。
    /// 上方粒子数量少且速度慢（"上方火花比较少"），下方直冲地面。每粒带 ±6° 角度抖动与 ±8% 速度抖动。
    /// 同时做批内红/橙受控配比：红比例 = 50%±15% 随机，洗牌决定每粒颜色。
    /// 粒子速度大小沿用系统 startSpeed 的 ±20% 随机值，只重写方向与位置系数。
    /// </summary>
    private System.Collections.IEnumerator AssignSparkPattern(GameObject go, Vector3 planeN, Color colorA, Color colorB)
    {
        yield return null;
        if (go == null) yield break;

        // 收集全部火花粒子（跳过火团）
        ParticleSystem[] systems = go.GetComponentsInChildren<ParticleSystem>(true);
        var sysList = new System.Collections.Generic.List<ParticleSystem>();
        var partsList = new System.Collections.Generic.List<ParticleSystem.Particle[]>();
        var countsList = new System.Collections.Generic.List<int>();
        int total = 0;
        foreach (ParticleSystem ps in systems)
        {
            if (ps.name == "FirePuff") continue;
            ParticleSystem.Particle[] arr = new ParticleSystem.Particle[ps.main.maxParticles];
            int n = ps.GetParticles(arr);
            if (n == 0) continue;
            sysList.Add(ps);
            partsList.Add(arr);
            countsList.Add(n);
            total += n;
        }
        if (total == 0) yield break;

        // 全局洗牌序（同时决定颜色与图案位置）
        int[] order = new int[total];
        for (int i = 0; i < total; i++) order[i] = i;
        for (int i = total - 1; i > 0; i--)
        {
            int j = UnityEngine.Random.Range(0, i + 1);
            int t = order[i]; order[i] = order[j]; order[j] = t;
        }
        float redRatio = UnityEngine.Random.Range(0.35f, 0.65f);
        int redCount = Mathf.RoundToInt(total * redRatio);

        // 爆炸面正交基：nm 朝玩家，side=平面内水平轴，平面内方向 dir(θ)=side·sinθ + up·cosθ（θ=0 正上、180 正下）
        Vector3 nm = planeN.normalized;
        Vector3 side = Vector3.Cross(Vector3.up, nm).normalized;
        float[] gravAll = new float[total]; // 上向火花的自适应重力系数（全局序），0=不施加

        // 图案分配表（θ 度, 速度系数）：棱 12 发（下多上少）→ 边 6 发 → 散点；超出的粒子走散点
        float[][] table = new float[][]
        {
            new float[] {180f, 1.20f}, new float[] {180f, 1.14f}, new float[] {180f, 1.10f}, // 正下 3 发
            new float[] {240f, 1.14f}, new float[] {240f, 1.08f}, // 左下棱
            new float[] {300f, 1.14f}, new float[] {300f, 1.08f}, // 右下棱
            new float[] {120f, 1.37f}, new float[] {120f, 1.29f}, // 左上棱（速度×1.4 补高度）
            new float[] {60f,  1.37f}, new float[] {60f,  1.29f}, // 右上棱
            new float[] {0f,   1.19f},                            // 正上 1 发
            new float[] {150f, 0.95f}, new float[] {210f, 0.95f}, // 下方两边
            new float[] {90f,  0.90f}, new float[] {270f, 0.90f}, // 两侧边
            new float[] {30f,  0.82f}, new float[] {330f, 0.82f}, // 上方两边
        };
        int edgeN = table.Length;

        for (int g = 0; g < total; g++)
        {
            int gi = order[g];
            int listIdx = 0, acc = 0;
            while (gi >= acc + countsList[listIdx]) { acc += countsList[listIdx]; listIdx++; }
            int localIdx = gi - acc;

            ParticleSystem.Particle p = partsList[listIdx][localIdx];
            p.startColor = g < redCount ? colorA : colorB;

            float theta, factor;
            if (g < edgeN)
            {
                theta = table[g][0] + UnityEngine.Random.Range(-6f, 6f);
                factor = table[g][1] * UnityEngine.Random.Range(0.92f, 1.08f);
            }
            else // 散点：限下半区+侧向（θ∈[95°,265°]），保证上方依旧稀少
            {
                theta = UnityEngine.Random.Range(95f, 265f);
                factor = UnityEngine.Random.Range(0.8f, 1.0f);
            }
            float tr = theta * Mathf.Deg2Rad;
            Vector3 dir = (side * Mathf.Sin(tr) + Vector3.up * Mathf.Cos(tr)).normalized;
            float speed = p.velocity.magnitude;
            p.velocity = dir * speed * factor;

            // 上向火花记录自适应重力：在 50% 剩余寿命时恰好掉头（前半向上飞、后半向下落）
            if (dir.y > 0.35f)
            {
                float vy = p.velocity.y;
                if (p.remainingLifetime > 0.02f) gravAll[gi] = 2f * vy / p.remainingLifetime;
            }

            partsList[listIdx][localIdx] = p;
        }

        for (int i = 0; i < sysList.Count; i++)
        {
            sysList[i].SetParticles(partsList[i], countsList[i]);
        }

        // 上向火花抛物线循环：每帧重新读取最新模拟状态（否则旧 position 写回会把粒子钉死在原地），
        // 只对上向粒子扣减 y 速度（下向/侧向火花不受影响），直至特效销毁
        while (true)
        {
            yield return null;
            // 销毁可能正好发生在 yield 期间：原来只在 while 条件里判 go，而恢复后先执行的是循环体，
            // 于是会拿到已销毁的 ParticleSystem → MissingReferenceException。恢复后立刻补判一次。
            if (go == null) yield break;
            float dt = Time.deltaTime;
            if (dt <= 0f) continue;
            int acc2 = 0;
            for (int i = 0; i < sysList.Count; i++)
            {
                // 单个系统被销毁（宿主还在）时跳过；acc2 必须照常推进，否则重力表整体错位
                if (sysList[i] == null) { acc2 += countsList[i]; continue; }
                ParticleSystem.Particle[] arr = partsList[i];
                int cnt = countsList[i];
                int nNow = sysList[i].GetParticles(arr);
                if (nNow < cnt) cnt = nNow;
                bool dirty = false;
                for (int k = 0; k < cnt; k++)
                {
                    float gr = gravAll[acc2 + k];
                    if (gr <= 0f) continue;
                    ParticleSystem.Particle p = arr[k];
                    p.velocity = new Vector3(p.velocity.x, p.velocity.y - gr * dt, p.velocity.z);
                    arr[k] = p;
                    dirty = true;
                }
                acc2 += cnt;
                if (dirty) sysList[i].SetParticles(arr, nNow);
            }
        }
    }

    /// <summary>
    /// 十字亮光的延展/收缩动画（prefab 内粒子曲线序列化不可靠，改由脚本驱动实例 localScale）：
    /// 前半程从中心延展（scale 0→1，即淡入），后半程向中心收缩（scale 1→0，即淡出）。
    /// 注意：StartCoroutine 会同步执行到第一个 yield，此处不能读 transform 当前 scale
    /// （spawn 时刚被置零作首帧淡入），基准直接用 Vector3.one。
    /// </summary>
    private System.Collections.IEnumerator ScaleCross(GameObject go, float lifetime)
    {
        Vector3 one = Vector3.one;
        float half = Mathf.Max(lifetime * 0.5f, 0.01f);
        float t = 0f;
        while (t < half && go != null)   // 同上：yield 期间宿主可能已被销毁
        {
            t += Time.deltaTime;
            go.transform.localScale = one * Mathf.Clamp01(t / half);
            yield return null;
        }
        t = 0f;
        while (t < half && go != null)
        {
            t += Time.deltaTime;
            go.transform.localScale = one * (1f - Mathf.Clamp01(t / half));
            yield return null;
        }
    }
}
