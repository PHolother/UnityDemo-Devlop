using System.Collections;
using UnityEngine;

/// <summary>
/// 玩家残影组件 — 对玩家 SkinnedMeshRenderer 做 BakeMesh 快照，生成半透明剪影网格。
/// 三种用法：
/// - CaptureFadingGhost(color, lifetime)：普通残影，短暂显示后渐隐销毁（100% 战意白影用）
/// - CaptureHeldGhost()：滞留残影（绝招乱舞用）——常驻不渐隐，
///   由 ReleaseAllToTarget(target, flightTime) 统一释放：所有滞留残影飞向目标后销毁。
/// 两套互不干扰：渐隐残影不进 heldGhosts，大招释放时不会被一起带走。
/// 剪影为纯色半透明（URP Unlit），不动美术资产。
/// </summary>
public class PlayerGhostTrail : MonoBehaviour
{
    [Header("剪影外观")]
    [Tooltip("剪影颜色（滞留残影）")]
    [SerializeField] private Color heldColor = new Color(0.4f, 0.8f, 1f, 0.45f);
    [Tooltip("剪影颜色（普通渐隐残影）")]
    [SerializeField] private Color fadeColor = new Color(0.4f, 0.8f, 1f, 0.4f);
    [Tooltip("渐隐残影存活时长（秒）")]
    [SerializeField] private float fadeDuration = 0.3f;

    private SkinnedMeshRenderer[] skinnedRenderers;
    private Material ghostMaterial; // 共享剪影材质（按实例 color 变体）

    private readonly ArrayList heldGhosts = new ArrayList();  // GameObject（滞留中，大招用）
    private readonly ArrayList fadingGhosts = new ArrayList(); // GameObject（渐隐中，100% 战意白影用）

    private void Awake()
    {
        skinnedRenderers = GetComponentsInChildren<SkinnedMeshRenderer>(true);
        Shader ghostShader = Shader.Find("Universal Render Pipeline/Unlit");
        if (ghostShader == null) ghostShader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
        if (ghostShader == null) ghostShader = Shader.Find("Sprites/Default");
        ghostMaterial = new Material(ghostShader);
        ghostMaterial.SetFloat("_Surface", 1f); // Transparent
        ghostMaterial.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        ghostMaterial.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        ghostMaterial.SetInt("_ZWrite", 0);
        ghostMaterial.renderQueue = 3000;
    }

    private void OnDisable()
    {
        // 组件被禁用/物体失活时协程会中断 ⇒ 渐隐中的剪影会永久留在世界里，这里兜底清场
        ClearAll();
    }

    private void OnDestroy()
    {
        ClearAll();
        if (ghostMaterial != null) Destroy(ghostMaterial);
    }

    /// <summary>
    /// 滞留残影：以玩家**当前实际位姿**烘焙快照，常驻显示——残影就是"玩家动画经过之处"留下的痕迹。
    /// 返回剪影的世界包围盒中心（探针校验用）。
    /// </summary>
    public Vector3 CaptureHeldGhost()
    {
        var go = BakeSnapshot(heldColor);
        if (go == null) return transform.position;
        SetAlpha(go, heldColor.a);
        heldGhosts.Add(go);
        return BoundsCenter(go, transform.position);
    }

    /// <summary>
    /// 普通渐隐残影（100% 战意白影）：按调用方给的颜色/寿命烘一张剪影，立即渐隐销毁。
    /// 复用本组件的 BakeMesh 管线，但**不进入** heldGhosts（不占大招的滞留列表）。
    /// </summary>
    public void CaptureFadingGhost(Color color, float lifetime)
    {
        CaptureFadingGhost(color, lifetime, 0);
    }

    /// <summary>
    /// 带同屏上限的渐隐残影：maxConcurrent &gt; 0 时保持「环形淘汰」——新的一张进来就把最旧的立即销毁，
    /// 因此画面上任何时刻最多只有 maxConcurrent 张（100% 战意白影＝3 张）。
    /// </summary>
    public void CaptureFadingGhost(Color color, float lifetime, int maxConcurrent)
    {
        var go = BakeSnapshot(color);
        if (go == null) return;
        fadingGhosts.Add(go);
        TrimFadingGhosts(maxConcurrent);
        StartCoroutine(FadeAndDestroy(go, color, Mathf.Max(0.05f, lifetime)));
    }

    /// <summary>超过同屏上限时从最旧的开始销毁（环形淘汰）。</summary>
    private void TrimFadingGhosts(int maxConcurrent)
    {
        if (maxConcurrent <= 0) return;
        while (fadingGhosts.Count > maxConcurrent)
        {
            GameObject oldest = fadingGhosts[0] as GameObject;
            fadingGhosts.RemoveAt(0);
            if (oldest != null) { CleanupSnapshot(oldest); Destroy(oldest); }
        }
    }

    /// <summary>普通渐隐残影（用 Inspector 里的 fadeColor / fadeDuration）。</summary>
    public void CaptureFadingGhost()
    {
        CaptureFadingGhost(fadeColor, fadeDuration);
    }

    /// <summary>只切绘制（SkinnedMeshRenderer.enabled），本体隐藏期间残影仍可烘焙：
    /// 采集时"先开→烘→立刻关"在同一次协程步进内完成，发生在渲染之前，肉眼不会闪一帧。</summary>
    public void SetRenderersVisible(bool visible)
    {
        if (skinnedRenderers == null) return;
        for (int i = 0; i < skinnedRenderers.Length; i++)
            if (skinnedRenderers[i] != null) skinnedRenderers[i].enabled = visible;
    }

    private static Vector3 BoundsCenter(GameObject go, Vector3 fallback)
    {
        var b = new Bounds(fallback, Vector3.zero);
        bool any = false;
        foreach (var mr in go.GetComponentsInChildren<MeshRenderer>())
        {
            if (!any) { b = mr.bounds; any = true; }
            else b.Encapsulate(mr.bounds);
        }
        return any ? b.center : fallback;
    }

    /// <summary>
    /// 释放所有滞留残影：飞向目标位置并渐隐销毁（绝招收尾演出）。
    /// </summary>
    public void ReleaseAllToTarget(Vector3 target, float flightTime)
    {
        foreach (GameObject go in heldGhosts)
        {
            if (go == null) continue;
            StartCoroutine(FlyToAndFade(go, target, flightTime));
        }
        heldGhosts.Clear();
    }

    /// <summary>立即销毁所有残影（滞留 + 渐隐，兜底清理）。</summary>
    public void ClearAll()
    {
        foreach (GameObject go in heldGhosts)
        {
            if (go != null) { CleanupSnapshot(go); Destroy(go); }
        }
        heldGhosts.Clear();

        foreach (GameObject go in fadingGhosts)
        {
            if (go != null) { CleanupSnapshot(go); Destroy(go); }
        }
        fadingGhosts.Clear();
    }

    private GameObject BakeSnapshot(Color color)
    {
        if (skinnedRenderers == null || skinnedRenderers.Length == 0) return null;

        var rootGo = new GameObject("GhostSnapshot");
        rootGo.transform.SetPositionAndRotation(transform.position, transform.rotation);

        foreach (var smr in skinnedRenderers)
        {
            if (!smr.enabled || smr.sharedMesh == null) continue;

            var mesh = new Mesh();
            smr.BakeMesh(mesh); // 顶点在 SMR 自身的局部空间

            var partGo = new GameObject(smr.name, typeof(MeshFilter), typeof(MeshRenderer));
            partGo.transform.SetParent(rootGo.transform, false);
            // BakeMesh 的输出要以 SMR 的世界位姿落位：用骨骼的 localPosition（相对父骨骼）挂到
            // 玩家根下会把每块蒙皮网格甩到错误位置（残影散架/整体偏到 BOSS 之外）
            partGo.transform.SetPositionAndRotation(smr.transform.position, smr.transform.rotation);
            partGo.transform.localScale = smr.transform.lossyScale;

            var mf = partGo.GetComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = partGo.GetComponent<MeshRenderer>();
            var mat = new Material(ghostMaterial);
            mat.color = color;
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }
        return rootGo;
    }

    private void SetAlpha(GameObject go, float a)
    {
        foreach (var mr in go.GetComponentsInChildren<MeshRenderer>())
        {
            // 用 sharedMaterial：剪影材质是每次快照新建的独立实例，
            // 走 .material 会再克隆一份（清理时回收不到，且每帧新建材质）
            if (mr.sharedMaterial != null)
            {
                var c = mr.sharedMaterial.color;
                c.a = a;
                mr.sharedMaterial.color = c;
            }
        }
    }

    private IEnumerator FlyToAndFade(GameObject go, Vector3 target, float flightTime)
    {
        Vector3 startPos = go.transform.position;
        Quaternion startRot = go.transform.rotation;
        float t = 0f;
        while (t < flightTime && go != null)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / flightTime);
            go.transform.position = Vector3.Lerp(startPos, target, Mathf.SmoothStep(0f, 1f, k));
            go.transform.rotation = Quaternion.Slerp(startRot, Quaternion.LookRotation(target - startPos), k);
            float a = heldColor.a * (1f - k);
            SetAlpha(go, Mathf.Max(a, 0f));
            yield return null;
        }
        if (go != null)
        {
            CleanupSnapshot(go);
            Destroy(go);
        }
    }

    /// <summary>渐隐销毁：用**真实时间**（卡肉/失衡慢放里残影也照常消失），结束时连 Mesh/材质一起回收。</summary>
    private IEnumerator FadeAndDestroy(GameObject go, Color color, float duration)
    {
        float t = 0f;
        float d = Mathf.Max(0.01f, duration);
        while (t < d && go != null)
        {
            t += Time.unscaledDeltaTime;
            SetAlpha(go, color.a * (1f - t / d));
            yield return null;
        }
        fadingGhosts.Remove(go);
        if (go != null)
        {
            CleanupSnapshot(go);
            Destroy(go);
        }
    }

    /// <summary>销毁快照时回收运行时新建的 Mesh 与材质实例（否则每次留影都泄漏一份）。</summary>
    private static void CleanupSnapshot(GameObject go)
    {
        var filters = go.GetComponentsInChildren<MeshFilter>(true);
        for (int i = 0; i < filters.Length; i++)
        {
            if (filters[i] != null && filters[i].sharedMesh != null) Destroy(filters[i].sharedMesh);
        }
        var renderers = go.GetComponentsInChildren<MeshRenderer>(true);
        for (int i = 0; i < renderers.Length; i++)
        {
            if (renderers[i] != null && renderers[i].sharedMaterial != null) Destroy(renderers[i].sharedMaterial);
        }
    }
}
