using Cinemachine;
using UnityEngine;

/// <summary>
/// 命中镜头摇晃控制器
/// 通过修改 FreeLook 各 Rig 的 Composer TrackedObjectOffset 实现轻微摇晃
/// 使用 Perlin 噪声生成自然抖动，摇晃结束后平滑回正
/// 挂载位置：Player Camara
/// </summary>
public class CameraShakeController : MonoBehaviour
{
    [Header("摇晃参数")]
    [Tooltip("摇晃持续时间（秒）")]
    [SerializeField] private float shakeDuration = 0.25f;

    [Tooltip("摇晃幅度（偏移量，单位：米）")]
    [SerializeField] private float shakeIntensity = 0.75f;

    [Tooltip("摇晃频率（噪声采样速度）")]
    [SerializeField] private float shakeFrequency = 30f;

    [Tooltip("摇晃衰减曲线\nX轴：时间进度0-1\nY轴：剩余强度比例0-1\n推荐：起始1→末期0的递减曲线")]
    [SerializeField] private AnimationCurve shakeDecay;

    private CinemachineFreeLook freeLook;
    private CinemachineComposer[] composers;
    private PlayerCameraFollow cameraFollow;
    private PlayerCameraAimTarget aimTarget;

    private Vector3[] baseOffsets;

    private float shakeTimer;
    private float currentDuration;
    private float currentIntensity;
    private float noiseSeed;

    private void Start()
    {
        freeLook = GetComponent<CinemachineFreeLook>();
        if (freeLook == null)
        {
            freeLook = GameObject.Find("Player Camara")?.GetComponent<CinemachineFreeLook>();
        }

        if (freeLook != null)
        {
            // 基准偏移统一由 PlayerCameraFollow 建立（3C 重构后注视高度已移交瞄准点，
            // 基准应为 0）。优先读它，避免"场景序列化值 / 每帧硬写 / Shake 缓存"三方不一致。
            cameraFollow = GetComponent<PlayerCameraFollow>();
            if (cameraFollow == null)
                cameraFollow = FindObjectOfType<PlayerCameraFollow>();
            aimTarget = cameraFollow != null ? cameraFollow.AimTarget : null;
            if (aimTarget == null)
                aimTarget = FindObjectOfType<PlayerCameraAimTarget>();

            Vector3 baseOffset = cameraFollow != null ? cameraFollow.BaseComposerOffset : Vector3.zero;

            composers = new CinemachineComposer[3];
            baseOffsets = new Vector3[3];
            for (int i = 0; i < 3; i++)
            {
                var rig = freeLook.GetRig(i);
                if (rig != null)
                {
                    composers[i] = rig.GetCinemachineComponent<CinemachineComposer>();
                    if (composers[i] != null)
                    {
                        baseOffsets[i] = baseOffset;
                        composers[i].m_TrackedObjectOffset = baseOffset; // 写回一致，清掉场景旧值(0,1.8,0)
                    }
                }
            }
        }

        if (shakeDecay == null || shakeDecay.length == 0)
        {
            shakeDecay = new AnimationCurve(
                new Keyframe(0f, 1f, -2f, -2f),
                new Keyframe(1f, 0f, 0f, 0f)
            );
        }
    }

    /// <summary>
    /// 触发镜头摇晃
    /// 震动期间再次命中：重置计时但保留噪声相位（noiseSeed 不重掷），
    /// 避免连续命中时噪声相位跳变造成视角高频撕裂感。
    /// </summary>
    public void TriggerShake(float intensityMultiplier = 1f)
    {
        if (composers == null) return;

        currentDuration = shakeDuration;
        currentIntensity = shakeIntensity * intensityMultiplier;
        shakeTimer = 0f;
        // 连续命中（震动尚未结束时再触发）保留相位平滑接续；全新震动才重掷种子
        if (shakeTimer >= currentDuration)
            noiseSeed = Random.Range(0f, 1000f);
    }

    private void Update()
    {
        if (composers == null) return;

        // 震动结束必须复位瞄准点注入偏移，否则命中后视角会一直偏着
        // （历史坑：旧实现震动结束时直接 return，Composer offset 残留最后一份噪声）。
        // Composer 一并写回基准值，保持"基准 + 噪声"语义的单一来源。
        if (shakeTimer >= currentDuration)
        {
            for (int i = 0; i < 3; i++)
            {
                if (composers[i] != null)
                    composers[i].m_TrackedObjectOffset = baseOffsets[i];
            }
            EnsureAimTarget();
            if (aimTarget != null)
                aimTarget.ShakeLocalOffset = Vector2.zero;
            return;
        }

        shakeTimer += Time.unscaledDeltaTime;
        float progress = Mathf.Clamp01(shakeTimer / currentDuration);
        float decay = shakeDecay.Evaluate(progress);
        float amplitude = currentIntensity * decay;

        // Y 向幅度减半：垂直抖动比水平更易引起观感不适（视角"点头"感），水平保留打击感
        float noiseX = (Mathf.PerlinNoise(noiseSeed, shakeTimer * shakeFrequency * 0.01f) - 0.5f) * 2f;
        float noiseY = (Mathf.PerlinNoise(noiseSeed + 100f, shakeTimer * shakeFrequency * 0.01f) - 0.5f) * 2f;

        Vector3 shakeOffset = new Vector3(noiseX * amplitude, noiseY * amplitude * 0.4f, 0f);

        // 【单一注入路径】震动只经瞄准点施加，Composer 恒为基准值。
        // 为什么不再震 Composer：
        //   ① 两条路径（Composer.m_TrackedObjectOffset 与瞄准点）作用于同一个注视点，
        //      叠加会让角幅度约翻倍；
        //   ② m_TrackedObjectOffset 是【LookAt 目标的旋转空间】（CinemachineComposer 内
        //      pos += LookAtTargetRotation * m_TrackedObjectOffset）。旧 LookAt 是 Proxy
        //      （根物体、单位旋转）= 世界系；新 LookAt 是玩家子物体 = 玩家系，水平噪声会
        //      变成"沿角色左右"，角色侧对相机时甚至变成沿视线纵深抖动。
        //   瞄准点路径用相机的 right/up 构造世界偏移，方向恒为画面右/上，不受上述影响。
        for (int i = 0; i < 3; i++)
        {
            if (composers[i] != null)
                composers[i].m_TrackedObjectOffset = baseOffsets[i];
        }

        EnsureAimTarget();
        if (aimTarget != null)
            aimTarget.ShakeLocalOffset = new Vector2(shakeOffset.x, shakeOffset.y);
    }

    /// <summary>
    /// 惰性解析瞄准点：它由 PlayerCameraFollow.Start 运行时创建，而两个脚本挂在同一个
    /// GameObject、Start 顺序未定义——若本组件 Start 先跑就会拿到 null。
    /// 每帧补一次解析（成功一次后不再进分支），避免震屏注入整局失效。
    /// </summary>
    private void EnsureAimTarget()
    {
        if (aimTarget != null) return;
        if (cameraFollow == null)
        {
            cameraFollow = GetComponent<PlayerCameraFollow>();
            if (cameraFollow == null) cameraFollow = FindObjectOfType<PlayerCameraFollow>();
        }
        aimTarget = cameraFollow != null ? cameraFollow.AimTarget : null;
        if (aimTarget == null)
            aimTarget = FindObjectOfType<PlayerCameraAimTarget>();
    }
}
