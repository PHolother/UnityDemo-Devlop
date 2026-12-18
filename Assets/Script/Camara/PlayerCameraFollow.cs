using Cinemachine;
using UnityEngine;

/// <summary>
/// 相机跟随初始化 — 配置 FreeLook 的目标分工（3C 重构：位置与瞄准解耦）。
///
/// 目标分工：
///   Follow   = CameraFollowProxy ：轨道中心跟随玩家（含前后向位置偏移）
///   LookAt   = PlayerCameraAimTarget（Player 子物体）：注视点 = 玩家 + 高度 + 侧向偏移
///
/// 为什么 LookAt 不再是 Proxy：
///   旧实现 Follow/LookAt 同为 Proxy，侧向偏移同时施加在"相机位置"和"注视点"上——
///   相机本体横移 0.6m，玩家在屏幕上是被"平移"出去的，与终末地/魂系"相机钉在人物身上、
///   只转注视点"的观感不同。改为 LookAt 独立承担偏移后，Follow 侧向分量恒为 0。
///
/// 与 CameraShakeController 的字段所有权：
///   Composer.m_TrackedObjectOffset 原先由本脚本每帧写 y=lookAtHeight、由 Shake 写噪声，
///   两者会互相覆盖。现在本脚本只【建立基准值一次】（BaseComposerOffset 公开给 Shake 读取），
///   Shake 负责"基准 + 噪声"。注视高度改由 PlayerCameraAimTarget.aimHeight 承担。
/// </summary>
public class PlayerCameraFollow : MonoBehaviour
{
    [SerializeField] private CinemachineFreeLook freeLook;
    [SerializeField] private CameraFollowProxy followProxy;

    [Tooltip("玩家 Transform（留空自动按 Player Tag 查找）")]
    [SerializeField] private Transform playerTransform;

    [Tooltip("Composer 基准偏移（米）。注视高度已移交 PlayerCameraAimTarget.aimHeight，这里应为 0")]
    [SerializeField] private Vector3 composerBaseOffset = Vector3.zero;

    [Tooltip("自动创建并接管 LookAt 瞄准点（关闭则保留场景里的 LookAt 设置，仅调试用）")]
    [SerializeField] private bool setupAimTarget = true;

    private PlayerCameraAimTarget aimTarget;

    /// <summary>
    /// Composer 基准偏移——CameraShakeController 读取它来构造"基准 + 噪声"，
    /// 避免两个脚本各写各的把对方覆盖掉。
    /// </summary>
    public Vector3 BaseComposerOffset => composerBaseOffset;

    /// <summary>当前生效的瞄准点（供 PlayerCameraReset 计算回正目标等）。</summary>
    public PlayerCameraAimTarget AimTarget => aimTarget;

    private void Awake()
    {
        // composerBaseOffset 是 SerializeField，反序列化即有值；这里只是把它真正写进
        // Composer（清掉场景里的旧值 (0,1.8,0)）。放在 Awake 是为了任何 Start 顺序下都已生效。
        if (freeLook == null)
            freeLook = GetComponent<CinemachineFreeLook>();
        if (followProxy == null)
            followProxy = FindObjectOfType<CameraFollowProxy>();
        if (playerTransform == null)
        {
            var player = GameObject.FindGameObjectWithTag("Player");
            if (player != null) playerTransform = player.transform;
        }

        ApplyComposerBaseOffset();
    }

    private void Start()
    {
        if (followProxy != null && freeLook != null)
        {
            // Follow = Proxy：轨道中心随 Proxy（前后向偏移仍在 Proxy 上）
            freeLook.Follow = followProxy.transform;

            if (setupAimTarget && playerTransform != null)
            {
                aimTarget = EnsureAimTarget();
                if (aimTarget != null)
                {
                    freeLook.LookAt = aimTarget.transform;
                    aimTarget.SnapToPlayer();
                }
            }
        }

        ResetOrbitalDamping();
    }

    /// <summary>
    /// 取得/创建玩家身下的瞄准点物体。放在 Player 下而不是场景根：
    /// 玩家被瞬移/换场景/重生时瞄准点自动跟随，不需要额外同步逻辑。
    /// </summary>
    private PlayerCameraAimTarget EnsureAimTarget()
    {
        var existing = playerTransform.GetComponentInChildren<PlayerCameraAimTarget>(true);
        if (existing != null)
        {
            WireAimTargetRefs(existing);
            return existing;
        }

        var go = new GameObject("CameraAimTarget");
        var t = go.transform;
        t.SetParent(playerTransform, false);
        t.localPosition = Vector3.zero;
        t.localRotation = Quaternion.identity;
        t.localScale = Vector3.one;

        var target = go.AddComponent<PlayerCameraAimTarget>();
        WireAimTargetRefs(target);
        return target;
    }

    private void WireAimTargetRefs(PlayerCameraAimTarget target)
    {
        // 用反射之外的方式注入私有字段会影响可维护性，这里直接走公开接口
        target.Bind(playerTransform, followProxy);
    }

    private void ApplyComposerBaseOffset()
    {
        if (freeLook == null) return;

        for (int i = 0; i < 3; i++)
        {
            var rig = freeLook.GetRig(i);
            if (rig == null) continue;

            var composer = rig.GetCinemachineComponent<CinemachineComposer>();
            if (composer == null) continue;

            composer.m_BiasX = 0f;
            composer.m_BiasY = 0f;
            composer.m_TrackedObjectOffset = composerBaseOffset;
        }
    }

    private void ResetOrbitalDamping()
    {
        if (freeLook == null) return;

        for (int i = 0; i < 3; i++)
        {
            var rig = freeLook.GetRig(i);
            if (rig == null) continue;

            var orbitalTransposer = rig.GetCinemachineComponent<CinemachineOrbitalTransposer>();
            if (orbitalTransposer == null) continue;

            orbitalTransposer.m_XDamping = 0f;
            orbitalTransposer.m_YDamping = 0f;
            orbitalTransposer.m_ZDamping = 0f;
        }
    }
}
