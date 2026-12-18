using System;
using System.Collections;
using UnityEngine;

/// <summary>
/// 招架特效 — 刺球（没有球，只有刺）：约 20 根锥形刀光刺按斐波那契球面均匀分布，
/// 从玩家刀尖沿四面八方刺出。（v3：v1 粒子拉长、v2 六轴交叉面片均被否——六根固定轴
/// 投影出来是"放射光线图标"感；实体锥形刺底粗顶尖，任意角度都是"一根刺"。）
/// 刺=8 棱锥网格（底半径=spikeWidth、高=设计长度），加法材质，贴图沿刺长渐变
/// （基部白热→黄→尖端透明，基部略压暗防中心叠加成一坨）。
/// 锚点：玩家头面前——头部骨骼位置沿"朝向相机"的水平方向偏移 headFrontDistance
/// （招架当帧快照，固定不动不跟随；第三视角下即脸前，且不被头/身体遮挡）。
/// 寿命：出现即满长（无弹出过渡），存活 lifetime 秒后立刻整体销毁（无回缩过渡，硬切）。
/// 本特效=一次性静态呈现，无需每帧驱动（PlayerHitVFX.ScaleCross 同款"脚本驱动实例"先例中仅剩
/// 生成当帧的成形调用）；旋风连击快速重复招架时多组刺球可并存（每次 Instantiate 独立物体）。
/// 红线：本特效在招架裁决链路内调用（PlayerGuardController.AdjudicateHit 招架分支，
/// CombatHandler.HandleHit 的 verdict != Fail 保留音效/卡肉/镜头晃链路上）——
/// 全程 null 守卫 + try/catch 包裹，任何异常只丢弃特效并写警告，绝不打断裁决链。
/// </summary>
public class PlayerParryVFX : MonoBehaviour
{
    [Header("引用")]
    [Tooltip("刺球预制体（ParrySpikes.prefab：根物体 + N 根锥形刺子物体）")]
    [SerializeField] private GameObject parrySpikesPrefab;
    [Header("位置")]
    [Tooltip("特效出现位置=玩家头面前（招架当帧快照固定）：头部骨骼位置 + 沿朝向相机的水平方向偏移本值（米）；找不到头部骨骼退眼高")]
    [SerializeField] private float headFrontDistance = 0.35f;

    [Header("形状")]
    [Tooltip("刺长倍率（1=预制体设计长度，单根约 2m、含 ±15% 天然参差）")]
    [SerializeField] private float spikeLength = 1f;
    [Tooltip("刺根部粗细（米，底面半径；锥体向尖端自然收拢；0.03≈针）")]
    [SerializeField] private float spikeWidth = 0.03f;

    [Header("寿命")]
    [Tooltip("刺球寿命（秒）：出现即满长，存活到点后立刻消失（无过渡硬切）。默认 0.08s 闪刺")]
    [SerializeField] private float lifetime = 0.08f;

    [Header("颜色")]
    [Tooltip("刺的颜色乘色（默认白=贴图原色；与渐变档色相乘）")]
    [SerializeField] private Color spikeColor = Color.white;
    [Tooltip("白→橙渐变混杂开关（true=刺群按 colorSteps 档从白到橙分布，任意档占比差≤约2%）")]
    [SerializeField] private bool colorRampEnabled = true;
    [Tooltip("渐变档数（≥8：白→橙至少 8 个版本）")]
    [SerializeField] private int colorSteps = 8;
    [Tooltip("渐变首色（纯白）")]
    [SerializeField] private Color rampStart = Color.white;
    [Tooltip("渐变末色（饱和橙；与白按档硬切混杂，避免线性 Lerp 中间档偏黄）")]
    [SerializeField] private Color rampEnd = new Color(1f, 0.42f, 0.05f);

    [Header("十字刀光（ParryCross.prefab）")]
    [Tooltip("十字刀光预制体（左右长/上下短的十字；翼色=贴图白橙渐变与刺同色系，中心核心纯白 2.5 倍线宽）")]
    [SerializeField] private GameObject crossPrefab;
    [Header("复用攻击火花")]
    [Tooltip("复用玩家攻击命中敌人的火花特效（PlayerHitVFX.SpawnSparksAt 同款，粒子自带寿命）")]
    [SerializeField] private bool reuseHitSpray = true;
    [Tooltip("十字寿命（秒）：与两段生长总时长一致，生长完即消失（默认 0.08s）")]
    [SerializeField] private float crossLifetime = 0.08f;
    [Tooltip("十字生长阶段一（秒）：此段内快速长到 crossFastRatio（0.08s 总长按 70%≈0.056s 长到 90%）")]
    [SerializeField] private float crossFastTime = 0.056f;
    [Tooltip("十字阶段一结束时的长度比例（0.9 = 90%；余下 10% 在剩余时间内补完）")]
    [SerializeField] private float crossFastRatio = 0.9f;

    /// <summary>自动查找并缓存的玩家头部骨骼。</summary>
    private Transform cachedHead;

    /// <summary>招架特效入口（PlayerGuardController 招架分支调用）。attacker = BOSS 根物体。
    /// 刺球 + 十字刀光在同一刀尖位置快照生成，彼此独立（任一缺失/失败不影响另一）</summary>
    public void OnParry(GameObject attacker)
    {
        try
        {
            Vector3 tipPos;
            if (!TryResolveHeadFront(out tipPos)) return;

            if (parrySpikesPrefab != null)
            {
                GameObject spikes = Instantiate(parrySpikesPrefab, tipPos, Quaternion.identity, null);
                if (spikes != null)
                {
                    ApplyShapeAndColors(spikes); // 出现即满长（无弹出过渡）+ 套用宽度/长度/档色
                    Destroy(spikes, lifetime);   // 到点立刻消失（无回缩过渡，硬切）
                }
            }

            if (crossPrefab != null) SpawningCross(tipPos); // 贴屏十字：两段生长（0.056s 长到 90% + 0.024s 补 10%）

            TrySpawnHitSpray(tipPos); // 复用的攻击火花（同头面前位置，粒子自带寿命）
        }
        catch (Exception e)
        {
            // 红线：裁决链路内任何异常只丢特效，不外抛
            Debug.LogWarning("[PlayerParryVFX] 招架特效生成失败（已忽略，不影响招架链路）：" + e.Message);
        }
    }

    /// <summary>已缓存的玩家攻击火花生成器（PlayerHitVFX，懒获取）。</summary>
    private PlayerHitVFX hitVFX;

    /// <summary>
    /// 复用玩家攻击命中敌人的火花特效（PlayerHitVFX.SpawnSparksAt 同款：六边形爆炸面+上向自适应重力，
    /// 样式与寿命完全一致）。faceDir=朝观察者一侧的水平方向（头部→相机）。
    /// </summary>
    private void TrySpawnHitSpray(Vector3 atPos)
    {
        try
        {
            if (!reuseHitSpray) return;
            if (hitVFX == null) hitVFX = GetComponent<PlayerHitVFX>();
            if (hitVFX == null) return;
            Camera cam = Camera.main;
            Vector3 face = Vector3.up;
            if (cam != null)
            {
                Vector3 f = cam.transform.position - atPos;
                f.y = 0f;
                if (f.sqrMagnitude > 0.0001f) face = f.normalized;
            }
            hitVFX.SpawnSparksAt(atPos, face);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[PlayerParryVFX] 复用火花失败（已忽略，不影响招架链路）：" + e.Message);
        }
    }

    /// <summary>
    /// 十字刀光生成：位置=招架当帧刀尖快照（与刺球同锚）；向相机贴屏（十字上方=世界上方，
    /// 地面上的投影十字不乱转）；两段生长——阶段一 crossFastTime 内快速长到 crossFastRatio，
    /// 阶段二剩余时间补满 10%，总长 crossLifetime 后立刻整体销毁。
    /// </summary>
    private void SpawningCross(Vector3 atPos)
    {
        GameObject cross = Instantiate(crossPrefab, atPos, Quaternion.identity, null);
        if (cross == null) return;
        StartCoroutine(CrossGrowRoutine(cross));
        Destroy(cross, crossLifetime);
    }

    /// <summary>十字两段生长协程（Time.deltaTime 驱动；go 销毁后根 fake-null 判空跳过，不抛异常）。</summary>
    private IEnumerator CrossGrowRoutine(GameObject cross)
    {
        Transform root = cross.transform;
        if (root == null) yield break;

        // 贴屏朝向：面朝相机（水平分量），上方=世界上方（投影十字不乱转）
        Camera cam = Camera.main;
        if (cam != null)
        {
            Vector3 fwd = cam.transform.position - root.position;
            fwd.y = 0f;
            if (fwd.sqrMagnitude > 0.0001f)
                root.rotation = Quaternion.LookRotation(fwd.normalized, Vector3.up);
        }

        // 缓存基准缩放（预制体整型 Quad；此后仅乘统一倍率，防逐帧叠加）
        int n = root.childCount;
        Vector3[] bases = new Vector3[n];
        for (int i = 0; i < n; i++) bases[i] = root.GetChild(i).localScale;

        float phase1 = Mathf.Max(0.0001f, crossFastTime);                       // 0.07s：快长段
        float phase2 = Mathf.Max(0.0001f, Mathf.Max(0f, crossLifetime - crossFastTime)); // 0.03s：补全段
        float t = 0f;
        while (t < phase1)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / phase1);
            // 阶段一起点=1（预制体已整型）→ crossFastRatio（90%）
            SetCrossScale(root, bases, 1f - (1f - crossFastRatio) * (1f - k));
            yield return null;
        }
        SetCrossScale(root, bases, crossFastRatio);

        t = 0f;
        while (t < phase2)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / phase2);
            SetCrossScale(root, bases, Mathf.Lerp(crossFastRatio, 1f, k)); // 90%→100%（补完 10%）
            yield return null;
        }
        SetCrossScale(root, bases, 1f);
    }

    /// <summary>十字整体缩放：各子物体 localScale = 基准 × 统一倍率（root 已销毁则跳过）。</summary>
    private void SetCrossScale(Transform root, Vector3[] bases, float scale)
    {
        if (root == null) return;
        for (int i = 0; i < root.childCount && i < bases.Length; i++)
        {
            Transform c = root.GetChild(i);
            if (c == null) continue;
            c.localScale = new Vector3(bases[i].x * scale, bases[i].y * scale, bases[i].z * scale);
        }
    }

    /// <summary>
    /// 格挡成功专用：只发火花（不生成刺球/十字刀光）。格挡成功玩家挨打回弹，
    /// 火花在头面前溅射（与普攻命中间款时机）。调用方=PlayerGuardController 的 Block 分支。
    /// </summary>
    public void OnBlockSparks()
    {
        try
        {
            if (!reuseHitSpray) return; // 同开关：关火花时此入口也静默（格挡只影响火花，无刺球/十字）
            Vector3 atPos;
            if (!TryResolveHeadFront(out atPos)) return;
            TrySpawnHitSpray(atPos);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[PlayerParryVFX] 格挡火花生成失败（已忽略，不影响格挡链路）：" + e.Message);
        }
    }

    /// <summary>
    /// 刺球成形（出现即满长，无过渡）：套用 spikeWidth（底半径）、spikeLength（长度倍率，
    /// y = 预制体设计长 × 倍率）、白→橙 8 档渐变档色（MPB 注入，不实例化材质）。
    /// </summary>
    private void ApplyShapeAndColors(GameObject go)
    {
        Transform root = go.transform;
        int n = root.childCount;
        MaterialPropertyBlock mpb = new MaterialPropertyBlock();
        for (int i = 0; i < n; i++)
        {
            Transform ct = root.GetChild(i);
            Vector3 s = ct.localScale;
            s.x = spikeWidth;        // 底部粗细（网格底半径=1，scale 即米）
            s.z = spikeWidth;
            s.y = s.y * spikeLength; // 满长 = 设计长 × 倍率（出现即满长）
            ct.localScale = s;
            // 橙白混杂：档位按偶/奇硬切双色（偶=白，奇=橙），而非线性渐变——
            // 线性 Lerp 的中间档（白→橙之间）是偏黄的淡橙，用户反馈整体偏黄；
            // 硬切后白档与橙档数量均匀（各半，档数量差≤约2%），混杂比例差 0%（≤30% 红线内）。
            // 档色经 MPB 乘 spikeColor 注入——贴图保持纯白，色彩只由档位决定
            Color tint = spikeColor;
            if (colorRampEnabled && colorSteps >= 1)
            {
                int idx = Mathf.Clamp(i * colorSteps / n, 0, colorSteps - 1);
                Color ramp = (idx % 2 == 0) ? rampStart : rampEnd;
                tint = new Color(spikeColor.r * ramp.r, spikeColor.g * ramp.g, spikeColor.b * ramp.b, spikeColor.a * ramp.a);
            }
            mpb.SetColor("_Color", tint);
            MeshRenderer mr = ct.GetComponent<MeshRenderer>();
            if (mr != null) mr.SetPropertyBlock(mpb);
        }
    }

    /// <summary>
    /// 解析特效锚点=玩家头面前（招架当帧快照，固定不动不跟随）：头部骨骼（本物体子层级按名字
    /// 找含 head 的骨骼并缓存）兜底眼高（本物体 + 1.6m）；沿"朝向相机"的水平方向偏移
    /// headFrontDistance——第三视角下这就是脸前，且不被头/身体遮挡；无相机退回玩家面朝方向。
    /// 全程 null 守卫，不抛异常。
    /// </summary>
    private bool TryResolveHeadFront(out Vector3 pos)
    {
        pos = Vector3.zero;
        if (cachedHead == null)
        {
            Transform[] mine = GetComponentsInChildren<Transform>(true);
            for (int i = 0; i < mine.Length; i++)
            {
                if (mine[i] != null && mine[i].name.ToLower().Contains("head"))
                {
                    cachedHead = mine[i];
                    break;
                }
            }
        }
        Vector3 headPos = cachedHead != null ? cachedHead.position : transform.position + Vector3.up * 1.6f;
        Vector3 fwd = transform.forward;
        fwd.y = 0f;
        fwd = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;
        Camera cam = Camera.main;
        if (cam != null)
        {
            Vector3 toCam = cam.transform.position - headPos;
            toCam.y = 0f;
            if (toCam.sqrMagnitude > 0.0001f) fwd = toCam.normalized;
        }
        pos = headPos + fwd * headFrontDistance;
        pos.y = headPos.y; // 保持在头高（水平偏移不抬升）
        return true;
    }
}
