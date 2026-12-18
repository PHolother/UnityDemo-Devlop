using UnityEngine;

/// <summary>
/// 场地硬边界（2026-10-18）—— 把玩家 / BOSS 的根位置每帧夹在竞技场内表面矩形里。
///
/// 为什么需要它：攻击吸附（PlayerAttack 直线 Lerp）、突刺、处决落位、大招传送/乱舞，
/// 都是**直接写 transform.position**（绕过 CharacterController），四面墙的 BoxCollider 拦不住，
/// 结果只要放攻击/大招就能被塞到墙外。物理层面拦不住的东西，只能在这一层兜住。
///
/// 做法：LateUpdate 里（晚于所有 Update / 协程 / 根运动写位置）按各目标自己的
/// CharacterController.radius 把 XZ 夹进「墙内表面矩形」。只改 XZ、不改高度与朝向；
/// 正常走路本来就撞墙，这里不会产生额外手感，只在**本会被塞出墙外**时生效。
/// 安全：任何异常只 Debug.LogWarning，不影响战斗。
/// </summary>
public class ArenaBoundary : MonoBehaviour
{
    [Header("场地内表面（世界坐标）")]
    [Tooltip("竞技场内表面矩形的中心（XZ）。默认 (0,0,25) = 场地中心")]
    [SerializeField] private Vector3 center = new Vector3(0f, 0f, 25f);
    [Tooltip("内宽（米，X）× 内长（米，Z）。默认 40 × 60（墙内表面 x = ±20、z = −5~55）")]
    [SerializeField] private Vector2 size = new Vector2(40f, 60f);
    [Tooltip("额外收缩（米）：贴墙再留一点余量，避免视觉穿模")]
    [SerializeField] private float extraPadding = 0.02f;

    [Header("要夹住的对象")]
    [Tooltip("留空 = 每帧按 Player / Enemy 标签自动找；也可以手动拖玩家与 BOSS 的根物体进来")]
    [SerializeField] private Transform[] targets;

    [Tooltip("目标身上没有 CharacterController 时使用的半径（米）")]
    [SerializeField] private float fallbackRadius = 0.3f;

    [Tooltip("调试：每次夹住时打一条 Log（只在真的越界时打，平时零开销）")]
    [SerializeField] private bool logWhenClamped = false;

    private CharacterController[] cachedControllers;
    private bool[] resolved;
    private int resolveCooldown;

    /// <summary>是否在本帧真的夹过位置（供外部探针查询）。</summary>
    public bool ClampedThisFrame { get; private set; }

    private void Awake()
    {
        EnsureArrays();
    }

    private void LateUpdate()
    {
        try
        {
            ClampedThisFrame = false;
            EnsureTargets();
            if (targets == null || targets.Length == 0) return;

            float minX = center.x - size.x * 0.5f + extraPadding;
            float maxX = center.x + size.x * 0.5f - extraPadding;
            float minZ = center.z - size.y * 0.5f + extraPadding;
            float maxZ = center.z + size.y * 0.5f - extraPadding;

            for (int i = 0; i < targets.Length; i++)
            {
                Transform t = targets[i];
                if (t == null) continue;

                float r = RadiusOf(i);
                float loX = minX + r, hiX = maxX - r;
                float loZ = minZ + r, hiZ = maxZ - r;
                if (loX > hiX) loX = hiX = (loX + hiX) * 0.5f; // 场地比角色还小的极端情况
                if (loZ > hiZ) loZ = hiZ = (loZ + hiZ) * 0.5f;

                Vector3 p = t.position;
                float x = Mathf.Clamp(p.x, loX, hiX);
                float z = Mathf.Clamp(p.z, loZ, hiZ);
                if (Mathf.Abs(x - p.x) < 0.0001f && Mathf.Abs(z - p.z) < 0.0001f) continue;

                t.position = new Vector3(x, p.y, z);
                ClampedThisFrame = true;
                if (logWhenClamped)
                    Debug.Log("[ArenaBoundary] " + t.name + " 越界被夹回：(" + p.x.ToString("F2") + ", " + p.z.ToString("F2")
                        + ") → (" + x.ToString("F2") + ", " + z.ToString("F2") + ")", this);
            }
        }
        catch (System.Exception e)
        {
            Debug.LogWarning("[ArenaBoundary] 边界修正失败（已忽略）：" + e.Message, this);
        }
    }

    private void EnsureArrays()
    {
        int n = targets != null ? targets.Length : 0;
        if (cachedControllers == null || cachedControllers.Length != n)
        {
            cachedControllers = new CharacterController[n];
            resolved = new bool[n];
        }
    }

    /// <summary>目标为空或含空位时，按标签补全（玩家 / BOSS），每秒最多重试一次。</summary>
    private void EnsureTargets()
    {
        EnsureArrays();
        bool needFind = targets == null || targets.Length == 0;
        if (!needFind)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] == null) { needFind = true; break; }
            }
        }
        if (!needFind) return;
        if (resolveCooldown > 0) { resolveCooldown--; return; }
        resolveCooldown = 60; // ≈1 秒（60fps）

        GameObject player = null, boss = null;
        try { player = GameObject.FindGameObjectWithTag("Player"); } catch (System.Exception) { }
        try { boss = GameObject.FindGameObjectWithTag("Enemy"); } catch (System.Exception) { }

        var list = new System.Collections.Generic.List<Transform>();
        if (player != null) list.Add(player.transform);
        if (boss != null) list.Add(boss.transform);
        if (list.Count == 0) return;

        targets = list.ToArray();
        cachedControllers = new CharacterController[targets.Length];
        resolved = new bool[targets.Length];
    }

    private float RadiusOf(int index)
    {
        if (cachedControllers == null || index < 0 || index >= cachedControllers.Length) return fallbackRadius;
        if (!resolved[index])
        {
            resolved[index] = true;
            cachedControllers[index] = targets[index] != null ? targets[index].GetComponent<CharacterController>() : null;
        }
        CharacterController cc = cachedControllers[index];
        return cc != null ? Mathf.Max(0.01f, cc.radius) : Mathf.Max(0.01f, fallbackRadius);
    }

    /// <summary>把任意点夹进场地内表面（供大招/处决在写入前预夹，避免先写出去再被拉回）。</summary>
    public Vector3 ClampPoint(Vector3 worldPos, float radius = 0.3f)
    {
        float minX = center.x - size.x * 0.5f + extraPadding + radius;
        float maxX = center.x + size.x * 0.5f - extraPadding - radius;
        float minZ = center.z - size.y * 0.5f + extraPadding + radius;
        float maxZ = center.z + size.y * 0.5f - extraPadding - radius;
        return new Vector3(Mathf.Clamp(worldPos.x, minX, maxX), worldPos.y, Mathf.Clamp(worldPos.z, minZ, maxZ));
    }
}
