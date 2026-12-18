using System.Collections;
using UnityEngine;

/// <summary>
/// 玩家绝招（R 键）——战意≥200% 可放，必扣当前全部战意。
/// 全程玩家无敌（Hurtbox 禁用）+ BOSS AI 压制 + 视角锁死。
/// 编排：蓄力（0.5x，2.17s，镜头拉远取景）→ 传送 BOSS 身前 →
/// 乱舞（16 刀穿针线：每记直线穿越冲刺贴轴掠过 BOSS 冲到对侧停点，停点方位每段旋 22.5°
/// 交织环绕，接近时挥刀、贴轴结算，零停顿零倒退；残影 15 张每 22.5° 均布相邻 ≈3.8m）→
/// 收尾（穿体冲向对称点→转身 → 残影冲 BOSS → 大伤害+强顿帧 → 特写 →
/// 逐帧贴合 FreeLook 机位 → 0 跳变交还视角）。从 PlayerAttack 拆分独立。
/// </summary>
public class PlayerUltimateSkill : MonoBehaviour
{
    [Header("绝招（R 键，战意≥200% 可放）")]
    [Tooltip("绝招伤害倍率（按 A4 段伤害为基准，由 PlayerConfig.xlsx → PlayerUlt 表 ultDamageMultiplier 配置）")]
    [SerializeField] private float ultDamageMultiplier = 3f;
    [Tooltip("绝招命中附加失衡值（PlayerUlt 表 ultPoiseDamage 配置）")]
    [SerializeField] private float ultPoiseDamage = 40f;
    [Tooltip("大招冲击力（PlayerUlt 表 ultimateImpact 配置）。当前无读取方——大招伤害走协程直结不经 hitbox 管线，纯语义预留")]
    [SerializeField] private float ultimateImpact = 10f;
    [Tooltip("乱舞段伤害倍率（按 A4 段伤害为基准，PlayerUlt 表 ultSegDamageRatio 配置）")]
    [SerializeField] private float ultSegDamageRatio = 0.8f;
    [Tooltip("乱舞每段削韧（PlayerUlt 表 ultSegPoise 配置）")]
    [SerializeField] private float ultSegPoise = 15f;
    [Tooltip("收尾大伤害倍率（PlayerUlt 表 ultFinisherDamageRatio 配置）")]
    [SerializeField] private float ultFinisherDamageRatio = 2.5f;
    [Tooltip("收尾削韧（PlayerUlt 表 ultFinisherPoise 配置）")]
    [SerializeField] private float ultFinisherPoise = 40f;
    [Tooltip("乱舞每段固定伤害（绝对值；配置位置：Config/PlayerConfig.xlsx → PlayerUlt 表 ultSegFlatDamage）。" +
             "大于 0 时优先于 ultSegDamageRatio 倍率口径——数值方案要求大招是固定大数字，不随 A4 段伤害漂移")]
    [SerializeField] private float ultSegFlatDamage = 0f;
    [Tooltip("收尾固定伤害（绝对值；配置位置：Config/PlayerConfig.xlsx → PlayerUlt 表 ultFinisherFlatDamage）。" +
             "大于 0 时优先于 ultFinisherDamageRatio 倍率口径")]
    [SerializeField] private float ultFinisherFlatDamage = 0f;
    [Tooltip("距 BOSS 根的距离（米）：发动瞬移到 BOSS 身前这点；乱舞首尾两刀锚定 BOSS 背后的轴对称点（PlayerUlt 表 ultApproachDist 配置）")]
    [SerializeField] private float ultApproachDist = 1f;
    [Tooltip("索敌距离上限（PlayerUlt 表 ultLockRange 配置）")]
    [SerializeField] private float ultLockRange = 12f;
    [Tooltip("贴身内圈半径（米，绕 BOSS 的乱舞内环，残影贴身斩落点，ultOrbitRadius 配置）")]
    [SerializeField] private float ultOrbitRadius = 2f;
    [Tooltip("乱舞挥刀动画倍速：到位后按此倍速播本刀的 3 帧（0.35x→窗口 0.143s），决定每刀可读时长")]
    [SerializeField] private float ultSwingSpeed = 0.35f;
    [Tooltip("乱舞挥刀数（=残影数=走位段数）。Power_Attack_V02 乱舞段（65~117f）实测挥 16 刀（3 帧一刀）；每段=大位移定格→到位拨帧挥 3 帧+留影")]
    [SerializeField] private int ultDanceSwings = 16;
    [Tooltip("外扩环半径增量（米）：中间段残影半径在 ultOrbitRadius（贴身内圈，高度 0/0.8m）与 ultOrbitRadius+本值（外扩远端，高度 1.6/2.8m）间交替——环距拉开封残影间距（相邻最近 ≈2.5m）；每段位移走贝塞尔对穿 BOSS，落点远近不影响穿越（PlayerUlt 表 ultOrbitGap 配置）")]
    [SerializeField] private float ultOrbitGap = 3.5f;
    [Tooltip("大招攻击帧期间隐藏玩家本体（只留环绕 BOSS 的残影作为攻击主体，首段蓄力与收尾段恢复可见）。默认关=先验本体是否已精确走过环上点")]
    [SerializeField] private bool ultHideModelDuringDance = false;

    [Header("绝招镜头（环绕 BOSS）")]
    [Tooltip("环绕圈数：0.5=半圈（直接停在对称点，约 27°/s），1.5=一圈半（对称点+一整圈，约 74°/s）")]
    [SerializeField] private float ultOrbitTurns = 1.5f;
    [Tooltip("环绕方向：-1=俯视逆时针，1=顺时针")]
    [SerializeField] private float ultOrbitDir = -1f;
    [Tooltip("环绕角速度加成上限（0.2 = 最快只到基础角速度的 1.2 倍）")]
    [SerializeField] private float ultOrbitAccelRatio = 0.2f;
    [Tooltip("环绕半径（米）——要大于走位环半径数倍，玩家掠过镜头时不贴脸")]
    [SerializeField] private float ultOrbitCamRadius = 6.5f;
    [Tooltip("环绕高度（相对 BOSS 脚下）")]
    [SerializeField] private float ultOrbitCamHeight = 2f;
    [Tooltip("环绕期视野角（广角）")]
    [SerializeField] private float ultWideFov = 68f;
    [Tooltip("收尾特写视野角")]
    [SerializeField] private float ultCloseupFov = 40f;
    [Tooltip("收尾特写时长（秒）")]
    [SerializeField] private float ultCloseupTime = 0.7f;
    [Tooltip("特写方位：0=玩家正后，90=玩家右侧，135=玩家右前方")]
    [SerializeField] private float ultCloseupYaw = 135f;
    [Tooltip("特写距离（米）/高度（米）")]
    [SerializeField] private float ultCloseupDist = 2.2f;
    [SerializeField] private float ultCloseupHeight = 1.1f;
    [Tooltip("特写后回正常视角的时长（秒）")]
    [SerializeField] private float ultReturnTime = 0.6f;
    [Tooltip("PlayerUltFinish 前奏时长（秒，默认 1.5）：起播点 = 相机回正常视角前本值，让主体部分在「摆完 POSE / 相机回归」瞬间开始")]
    [SerializeField] private float ultFinishIntroDuration = 1.5f;

    private bool isUltimate;
    private PlayerUltimateVFX ultVfx; // 残影轨迹细线（每段穿斩到位后按「残影↔残影」精确画线）
    private bool ultRootMotionPrev; // 大招前 Animator.applyRootMotion 的原值（结束恢复）
    private Script.Base.Hitbox.HitboxController ultHitbox;
    private Transform ultTarget;
    private PlayerGhostTrail ghostTrail;
    private GameObject ultCamGo;
    private Cinemachine.CinemachineVirtualCamera ultVcam;
    private float ultBaseFov = 45f;
    private bool ultOrbitActive;
    private Vector3 orbitAnchorPos;   // 环绕启动瞬间的机位（从蓄力机位并入轨道）
    private Vector3 orbitBaseDir;     // 发动点侧方位（环绕 0° 基准）
    private Vector3 ultCastPos;       // 蓄力开始（按 R）瞬间的玩家位置=发动点
    private Vector3 ultCastBossPos;   // 同一瞬间记录的 BOSS 位置：连线与对称都以这两个快照为准，之后一律不读实时坐标
    private Script.Base.Hitbox.CharacterBlocker playerBlocker; // 玩家自身的角色阻挡（会把玩家从 BOSS 身上推开，演出期间必须关）
    private PlayerMove playerMoveRef; // 演出结束清残留移动速度用
    private bool modelHidden;         // 大招攻击帧隐藏本体中（残影采集时需临时现形）
    private Cinemachine.CinemachineFreeLook ultFreeLook;      // 正常视角相机（"Player Camara" 根物体上，交还前贴合其机位）
    private Cinemachine.CinemachineInputProvider ultCamInput; // 视角输入提供器（大招+过渡期间禁用）

    private Animator animator;
    private IMovementProvider movementProvider;
    private Script.Base.BattleAttribute.BattleAttributes battleAttributes;
    private PlayerAttack attack; // 取 A4 段伤害基准 + 攻击状态标记
    private PlayerGuardController guard; // 格挡/破防互斥：格挡中与 DisableControl+ 持锁中禁止发动
    private PlayerHurtController hurt;   // 受击强力控制：受击动画播完前禁止发动（任何操作不能取消受击）

    /// <summary>绝招演出中（命中削韧强化判定用）。</summary>
    public bool IsUltimateActive => isUltimate;

    /// <summary>组件被禁用（重载场景/被打断）时兜底收口大招音频，防止 BGM 被永久压在 0。</summary>
    private void OnDisable()
    {
        var audio = Script.Audio.AudioManager.Get();
        if (audio != null) audio.EndUltimateAudio();
    }

    void Start()
    {
        animator = GetComponent<Animator>();
        movementProvider = GetComponent<IMovementProvider>();
        battleAttributes = GetComponentInChildren<Script.Base.BattleAttribute.BattleAttributes>(true);
        attack = GetComponent<PlayerAttack>();
        guard = GetComponent<PlayerGuardController>();
        hurt = GetComponent<PlayerHurtController>();
        ultVfx = GetComponent<PlayerUltimateVFX>();
    }

    void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        // 首尾流程闸门：开始界面 / 结算界面禁止施放（GameFlow 未创建时默认 true，行为不变）
        if (GameFlowController.GameplayInputAllowed
            && UnityEngine.InputSystem.Keyboard.current != null
            && UnityEngine.InputSystem.Keyboard.current.rKey.wasPressedThisFrame)
        {
            TryUltimate();
        }
    }

    /// <summary>
    /// 绝招（R 键）：战意≥200% 且 12m 内有目标可放，必扣当前全部战意。
    /// 全程玩家无敌（Hurtbox 禁用）+ BOSS AI 压制。
    /// 对称点算法：按 R 瞬间同时记录"玩家位置 castPos + BOSS 位置 bossSnap"，
    /// 连线 line = bossSnap - castPos（水平），落点 = bossSnap + line（同长延长，中心对称）。
    /// 乱舞残影=本体经过之处留下的真实留痕：演出期间位移控制权收归协程
    /// （攻击锁 + 关玩家 CharacterBlocker），本体每帧钉死在传送锚点上，残影就在那一点以本体当前动画姿态烘焙。
    /// 镜头与玩家位移解耦：环绕角度为时间的解析函数，终点精确落在对称点方位。
    /// </summary>
    public void TryUltimate()
    {
        var will = battleAttributes != null ? battleAttributes.BattleWill : null;
        if (will == null || !will.CanUltimate() || isUltimate) return;
        // 突刺演出中不可发动：突刺协程收尾会解除攻击锁，会在演出中段交还移动控制
        var skill = GetComponent<PlayerSkill>();
        if (skill != null && skill.IsSkillActive) return;
        // 格挡/R 互斥；破防（DisableControl+）持锁中全锁
        if (guard != null && (guard.IsGuardActive || guard.IsControlLocked)) return;
        // 受击强力控制：受击动画播完前 R 也不可发动（任何操作都不能取消受击）
        if (hurt != null && hurt.IsStunned) return;

        ultTarget = FindUltimateTarget();
        if (ultTarget == null)
        {
            Debug.Log("[Ultimate] 12m 内无目标，绝招不可放");
            return;
        }

        will.ConsumeAll();
        isUltimate = true;
        BattleLog.Mark("ULT_START", "战意已清空");   // 探针：大招起手
        // 大招音频开始（2026-10-22 二轮）：蓄力 2s 内 BGM 渐消、雨声渐强 +10dB、音效渐闷并带轻微回声。
        // 用显式 Begin/End 而不是 isUltimate：用户口径的「大招结束」= 尾段伤害结算，比 isUltimate 早约 2s。
        var ultAudioStart = Script.Audio.AudioManager.Get();
        if (ultAudioStart != null) ultAudioStart.BeginUltimateAudio();
        // 大招冲击力写入（当前无读取方：协程直结伤害不走 CombatHandler 命中管线，纯语义预留）
        if (battleAttributes != null) battleAttributes.SetCurrentAttackImpact(ultimateImpact);
        // 演出轴的两个快照锚点：蓄力开始瞬间的玩家位置 + 此刻的 BOSS 位置。
        // 连线方向、线长、收尾对称点全部由这两个快照推出，之后不再读任何实时坐标。
        ultCastPos = transform.position;
        ultCastBossPos = ultTarget.position;
        if (attack != null) attack.SetAttacking(true); // 借攻击标记：演出期间挡普攻 buffer

        SetHurtboxEnabled(false);
        LockUltimateMovement();
        // 方案A（单变量验证）：关 root motion——玩家 Animator applyRootMotion=True +
        // Power_Attack_V02 的 BakeIntoPose XZ/Y 全开 + 无 OnAnimatorMove，
        // Animator 每帧把 Transform 写回 clip 绝对起始位姿，撤销协程位置写入
        //（传送"没生效"、收尾偏移、y 恒 0.00 三件怪事的共同根源）。
        // 玩家位移本就走 CharacterController，演出期位移全由协程直写，风险最低。
        ultRootMotionPrev = animator.applyRootMotion;
        animator.applyRootMotion = false;
        ghostTrail = GetComponent<PlayerGhostTrail>();
        if (ghostTrail == null) ghostTrail = gameObject.AddComponent<PlayerGhostTrail>();
        ultBossAI = SuppressBossAI();
        // 穿体防阻挡（复用突刺机制）：闪出弦距 BOSS 轴 0.49~0.70m 深穿胶囊——玩家 GravityScript
        // 的空中 CC.Move 去穿透会把玩家弹回 BOSS 表面（"尝试穿过但被阻挡"）。此调用停用
        // BOSS CC + 双方 Blocker/BlockerCapsule，并对玩家 CC×BOSS 全部实体 collider IgnoreCollision。
        if (ultBossAI != null) ultBossAI.SetPerformancePassThrough(true);

        CreateUltimateCamera();
        // 锁视角：挂起锁定取景修正器（它按主相机画面里 BOSS 投影直接驱动 FreeLook 轴，
        // 演出期间会把轴拉歪）+ 禁用视角输入——直到交还后完全回到正常视角才恢复操控
        ultFreeLook = UnityEngine.Object.FindObjectOfType<Cinemachine.CinemachineFreeLook>();
        if (ultFreeLook != null)
        {
            var camReset = ultFreeLook.GetComponent<PlayerCameraReset>();
            if (camReset != null) camReset.enabled = false;
            ultCamInput = ultFreeLook.GetComponent<Cinemachine.CinemachineInputProvider>();
            if (ultCamInput != null) ultCamInput.enabled = false;
        }
        animator.Play("PowerAttack", 0, 0f);
        StartCoroutine(UltimateSequence());
    }

    /// <summary>
    /// 演出期间把位移控制权完全交给协程：
    /// - 攻击锁：PlayerMove 不再 Move()/转向，残留 currentSpeed 也不会继续推人；
    /// - 玩家自身 CharacterBlocker：它会在与 BOSS 表面距离 &lt; minDistance 时把自己推开，
    ///   而发动点距 BOSS 只有 ultApproachDist，必然触发推挤，
    ///   把钉好的走位点带偏——所以演出期间关掉。
    /// </summary>
    private void LockUltimateMovement()
    {
        movementProvider.SetAttackLock(true);
        if (playerBlocker == null) playerBlocker = GetComponent<Script.Base.Hitbox.CharacterBlocker>();
        if (playerBlocker != null) playerBlocker.enabled = false;
    }

    private void UnlockUltimateMovement()
    {
        if (playerBlocker != null) playerBlocker.enabled = true;
        movementProvider.SetAttackLock(false);
        if (playerMoveRef == null) playerMoveRef = GetComponent<PlayerMove>();
        if (playerMoveRef != null) playerMoveRef.ResetMoveSpeed();
    }

    /// <summary>大招期间只切本体可见性（残影剪影是独立 GameObject，不受影响）。</summary>
    private void SetUltModelVisible(bool visible)
    {
        if (ghostTrail == null) return;
        ghostTrail.SetRenderersVisible(visible);
        modelHidden = !visible;
    }

    /// <summary>
    /// 乱舞段残影采集：以玩家**当前真实世界位姿**烘焙——残影就是本体动画经过此处的留痕，
    /// 位置与本体同源，结构上不可能脱节。
    /// 隐藏本体模式下先临时现形→烘焙→立即回隐（BakeSnapshot 只吃激活的 SkinnedMeshRenderer，同帧完成不会闪一帧）。
    /// </summary>
    private void CaptureDanceGhost(Vector3 anchor, int segIndex)
    {
        if (ghostTrail == null) return;
        if (modelHidden) ghostTrail.SetRenderersVisible(true);

        float dev = Vector3.Distance(transform.position, anchor);
        Vector3 ghostCenter = ghostTrail.CaptureHeldGhost();

        if (modelHidden) ghostTrail.SetRenderersVisible(false);

        Debug.Log("[GhostRing] 段 " + (segIndex + 1) + " 锚点 " + anchor.ToString("F2")
            + " | 本体 " + transform.position.ToString("F2") + "（偏差 " + dev.ToString("F2") + "m）"
            + " | 剪影中心 " + ghostCenter.ToString("F2")
            + " | 本体到剪影 " + Vector3.Distance(transform.position, ghostCenter).ToString("F2") + "m"
            + " | 距 BOSS快照 " + FlatDist(transform.position, ultCastBossPos).ToString("F2") + "m");
    }

    /// <summary>
    /// 索敌：锁定目标优先，否则取最近的带 Poise 目标（12m 内）。
    /// 返回值统一归一到战斗锚点（BOSS 根/AI 物体）——属性组件挂在带偏移的子物体上，
    /// 直接用子物体会把走位环、环绕中心、收尾点的坐标整体挪偏。
    /// </summary>
    private Transform FindUltimateTarget()
    {
        var ts = GetComponent<TargetingSystem>();
        if (ts != null && ts.HasTarget && ts.CurrentTarget != null)
        {
            var anchor = UltimateAnchor(ts.CurrentTarget);
            if (anchor != null && Vector3.Distance(transform.position, anchor.position) <= ultLockRange)
                return anchor;
        }

        Transform nearest = null;
        float best = ultLockRange;
        foreach (var p in UnityEngine.Object.FindObjectsOfType<Script.Base.BattleAttribute.Poise>())
        {
            var anchor = UltimateAnchor(p.transform);
            if (anchor == null) continue;
            float d = Vector3.Distance(transform.position, anchor.position);
            if (d < best) { best = d; nearest = anchor; }
        }
        return nearest;
    }

    /// <summary>属性组件宿主 → 战斗锚点：优先取带 BossAIController 的物体，否则取根。</summary>
    static Transform UltimateAnchor(Transform t)
    {
        if (t == null) return null;
        var ai = t.GetComponentInParent<BossAIController>();
        return ai != null ? ai.transform : t.root;
    }

    /// <summary>大招无敌：玩家层级内所有 Hurtbox 层碰撞体禁用/恢复。</summary>
    private void SetHurtboxEnabled(bool enabled)
    {
        int hurtLayer = LayerMask.NameToLayer("Hurtbox");
        foreach (var col in GetComponentsInChildren<Collider>(true))
        {
            if (col.gameObject.layer == hurtLayer) col.enabled = enabled;
        }
    }

    /// <summary>压制 BOSS AI（大招演出期间无法行动），返回 AI 控制器（结束时释放用）。</summary>
    private BossAIController ultBossAI;
    private BossAIController SuppressBossAI()
    {
        if (ultTarget == null) return null;
        var bossAI = ultTarget.GetComponentInParent<BossAIController>();
        if (bossAI == null) bossAI = ultTarget.root.GetComponent<BossAIController>();
        if (bossAI == null) bossAI = ultTarget.root.GetComponentInChildren<BossAIController>();
        if (bossAI == null)
        {
            Debug.LogWarning("[Ultimate] 未找到 BossAIController（AI 压制未生效）");
            return null;
        }
        bossAI.SuppressAI();
        return bossAI;
    }

    /// <summary>大招专用相机：高优先级裸 vcam（Body/Aim 清空，协程直接控制 transform）。</summary>
    private void CreateUltimateCamera()
    {
        ultCamGo = new GameObject("UltimateCamera");
        var vcam = ultCamGo.AddComponent<Cinemachine.CinemachineVirtualCamera>();
        vcam.Priority = 25; // FreeLook 为 10
        foreach (Cinemachine.CinemachineComponentBase comp in vcam.GetComponents<Cinemachine.CinemachineComponentBase>())
            Destroy(comp); // 清空 Body/Aim——transform 由协程直接控制
        ultCamGo.transform.position = transform.position - transform.forward * 5f + Vector3.up * 3f;
        ultCamGo.transform.LookAt(transform.position + Vector3.up * 1f);

        ultVcam = vcam;
        var mainCam = Camera.main;
        ultBaseFov = mainCam != null ? mainCam.fieldOfView : 45f;
        SetUltFov(ultBaseFov);
    }

    private void SetUltFov(float fov)
    {
        if (ultVcam == null) return;
        var lens = ultVcam.m_Lens; // LensSettings 是 struct，须取出—改—写回
        lens.FieldOfView = fov;
        ultVcam.m_Lens = lens;
    }

    /// <summary>
    /// FreeLook 实时轨道机位：按 Follow(Proxy) 位置 + XAxis/YAxis 对三 rig 插值，
    /// 复现 Cinemachine 自身的轨道计算——回位阶段贴合它，交还瞬间机位重合即 0 跳变。
    /// </summary>
    private static Vector3 FreeLookCamPos(Cinemachine.CinemachineFreeLook fl)
    {
        Transform target = fl.Follow != null ? fl.Follow.transform : fl.transform;
        float y = Mathf.Clamp01(fl.m_YAxis.Value);
        float radius, height;
        if (y > 0.5f) // Y 轴上半段：Middle→Top
        {
            float k = (y - 0.5f) * 2f;
            radius = Mathf.Lerp(fl.m_Orbits[1].m_Radius, fl.m_Orbits[2].m_Radius, k);
            height = Mathf.Lerp(fl.m_Orbits[1].m_Height, fl.m_Orbits[2].m_Height, k);
        }
        else          // 下半段：Bottom→Middle
        {
            float k = y * 2f;
            radius = Mathf.Lerp(fl.m_Orbits[0].m_Radius, fl.m_Orbits[1].m_Radius, k);
            height = Mathf.Lerp(fl.m_Orbits[0].m_Height, fl.m_Orbits[1].m_Height, k);
        }
        return target.position
            + Quaternion.AngleAxis(fl.m_XAxis.Value, Vector3.up) * Vector3.back * radius
            + Vector3.up * height;
    }

    /// <summary>
    /// 环绕取景：机位=绕 BOSS 的解析圆周，只由"时间+BOSS 位置"决定，与玩家的高频换位完全解耦。
    /// 角速度按 ω(t)=ω0·(1+a·t/T) 线性升到 1+a 倍；因 ω0 由总转角反解，终点精确落在对称点方位。
    /// 前 0.4s 用 SmoothStep 从蓄力机位并入轨道（速度连续，不弹）。
    /// </summary>
    private void OrbitUltimateCamera(Vector3 center, float t, float orbitDur, float omega0)
    {
        if (ultCamGo == null) return;
        float settle = Mathf.Clamp01(t / 0.4f);
        float angle = omega0 * t * (1f + ultOrbitAccelRatio * t / (2f * Mathf.Max(orbitDur, 0.01f)));
        Vector3 ideal = center
            + Quaternion.AngleAxis(ultOrbitDir * angle, Vector3.up) * orbitBaseDir * ultOrbitCamRadius
            + Vector3.up * ultOrbitCamHeight;

        Transform tr = ultCamGo.transform;
        tr.position = Vector3.Lerp(orbitAnchorPos, ideal, Mathf.SmoothStep(0f, 1f, settle));
        tr.LookAt(center + Vector3.up * 1.2f);
        SetUltFov(Mathf.Lerp(ultBaseFov, ultWideFov, settle));
    }

    /// <summary>环绕相机驱动协程：与演出协程并行，逐帧推进圆周（帧率无关，纯时间函数=零抖动）。</summary>
    private System.Collections.IEnumerator UltimateOrbitRoutine(float orbitDur, float omega0)
    {
        float t = 0f;
        while (ultOrbitActive && t < orbitDur)
        {
            t += Time.deltaTime;
            OrbitUltimateCamera(ultCastBossPos, Mathf.Min(t, orbitDur), orbitDur, omega0);
            yield return null;
        }
        if (ultOrbitActive) OrbitUltimateCamera(ultCastBossPos, orbitDur, orbitDur, omega0); // 停在终点方位
    }

    /// <summary>发动环绕：Δ=360°×圈数，ω0=Δ/(T·(1+a/2)) 保证 t=T 时正好停在对称点方位。</summary>
    private void StartUltimateOrbit(Vector3 bossPos, Vector3 castSideDir, float orbitDur)
    {
        float deltaDeg = 360f * ultOrbitTurns;
        float omega0 = deltaDeg / (Mathf.Max(orbitDur, 0.01f) * (1f + ultOrbitAccelRatio * 0.5f));
        orbitAnchorPos = ultCamGo != null ? ultCamGo.transform.position : bossPos + Vector3.back * 5f;
        orbitBaseDir = castSideDir; // 环绕 0° = 发动点方位（BOSS→玩家侧），转 n+0.5 圈后落在对称点
        ultOrbitActive = true;
        StartCoroutine(UltimateOrbitRoutine(orbitDur, omega0));
        Debug.Log("[UltCam] 环绕启动 Δ=" + deltaDeg + "° T=" + orbitDur.ToString("F2") + "s ω0=" + omega0.ToString("F1") + "°/s，起点方位=" + castSideDir.ToString("F2"));
    }

    static Vector3 FlatDir(Vector3 from, Vector3 to)
    {
        Vector3 d = to - from; d.y = 0f;
        return d.sqrMagnitude > 0.01f ? d.normalized : Vector3.forward;
    }

    static float FlatDist(Vector3 a, Vector3 b)
    {
        Vector3 d = b - a; d.y = 0f;
        return d.magnitude;
    }

    /// <summary>
    /// 大招取景：沿"焦点→玩家"方位线站到玩家身后，视线中心按 lookBias 压向焦点（BOSS），
    /// 位置/视线均做帧间阻尼（followSharp）——拉远、跟随、回位全靠连续插值保平滑。
    /// </summary>
    private void AimUltimateCamera(Vector3 focus, float dist, float height, float lookBias, float followSharp)
    {
        if (ultCamGo == null) return;
        Vector3 dir = FlatDir(focus, transform.position); // 玩家背后方位
        Transform tr = ultCamGo.transform;
        Vector3 want = transform.position + dir * dist + Vector3.up * height;
        tr.position = Vector3.Lerp(tr.position, want, Mathf.Clamp01(Time.deltaTime * followSharp));
        Vector3 look = Vector3.Lerp(transform.position + Vector3.up, focus + Vector3.up * 1.2f, lookBias);
        tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.LookRotation(look - tr.position, Vector3.up),
            Mathf.Clamp01(Time.deltaTime * followSharp));
    }

    /// <summary>
    /// PlayerUltFinish 对齐（2026-10-23 用户口径）：
    /// 主体（1.5s 后的收尾音）必须落在“大招动画彻底结束、镜头回归正常”的同一拍；
    /// finishAt = 从收尾段开始到 PowerAttack 播完的剩余时长（由动画 clip 实时计算）。
    /// </summary>
    private System.Collections.IEnumerator PlayUltFinishAligned(float finishAt)
    {
        float lead = Mathf.Max(0f, finishAt - Mathf.Max(0f, ultFinishIntroDuration));
        float t = 0f;
        while (t < lead)
        {
            t += Time.deltaTime;
            yield return null;
        }
        var audio = Script.Audio.AudioManager.Get();
        if (audio != null) audio.PlayUltimateFinish();
    }

    /// <summary>
    /// 当前 PowerAttack 状态从当前归一化帧走到结尾还需要多少秒（按给定 animator.speed 换算）。
    /// 用于把收尾伤害/镜头回归精确对齐到“动画彻底结束”。
    /// </summary>
    private float RemainingCurrentClipTime(float speed)
    {
        if (animator == null) return 0f;
        float len = 4f; // PowerAttack 240f @60fps 兜底
        var clips = animator.GetCurrentAnimatorClipInfo(0);
        if (clips != null && clips.Length > 0 && clips[0].clip != null)
            len = Mathf.Max(0.01f, clips[0].clip.length);
        float nt = animator.GetCurrentAnimatorStateInfo(0).normalizedTime;
        nt -= Mathf.Floor(nt);
        float remain = (1f - nt) * len / Mathf.Max(0.01f, speed);
        return Mathf.Max(0f, remain);
    }

    private System.Collections.IEnumerator UltimateSequence()
    {
        var bossPoise = ultTarget.GetComponentInChildren<Script.Base.BattleAttribute.Poise>();
        var hitVfx = GetComponent<PlayerHitVFX>();
        var will = battleAttributes.BattleWill;

        // ===== 阶段 1：蓄力（动画 0~65f @0.5x = 2.17s），镜头拉远并取景"玩家→BOSS+走位环" =====
        animator.speed = 0.5f;
        float t = 0f;
        while (t < 2.17f)
        {
            t += Time.deltaTime;
            float k = Mathf.Clamp01(t / 2.17f);
            float bossDist = FlatDist(transform.position, ultCastBossPos);
            // 拉远量随玩家-BOSS 距离自适应，保证 BOSS 与残影环都进画
            float camDist = Mathf.Lerp(4f, Mathf.Max(7.5f, bossDist * 0.9f + 3f), k);
            AimUltimateCamera(ultCastBossPos, camDist, 1.5f + camDist * 0.3f, 0.45f, 6f);
            yield return null;
        }

        // ===== 阶段 2：蓄力完成、进入攻击帧 = 直接传送到 BOSS 身前（不再滑移）=====
        animator.speed = 0f;
        // 演出轴 = "发动点(ultCastPos) → 当时的 BOSS(ultCastBossPos) → 同长延长线对面"。
        // 两端都取自按 R 瞬间的快照，蓄力期任何漂移都不会把对称轴带偏。
        Vector3 line = ultCastBossPos - ultCastPos; line.y = 0f;      // 连线向量：方向=发动点→BOSS，长度=线长
        float castDist = line.magnitude;
        Vector3 bossDir = castDist > 0.001f ? line / castDist : transform.forward;
        Vector3 castPoint = ultCastBossPos - bossDir * ultApproachDist;
        castPoint.y = ultCastBossPos.y; // 高度锚定 BOSS 地面：玩家腾空/受击浮空时按 R 也不再偶发落点偏移
        // 乱舞节奏：每段 = 一记大位移穿斩（环点→贴轴穿越→下一环点，挥砍在接近段触发、贴轴瞬间结算）
        int hitSegments = Mathf.Max(1, ultDanceSwings);                       // 16 刀
        float swingDur = 3f / 60f / Mathf.Max(0.01f, ultSwingSpeed);          // 单刀动画窗口 0.143s（横跨穿越段）
        float segDur = 3.6f / hitSegments;                                    // 单段位移时长（总长卡 3.6s 红线）
        float danceTotal = hitSegments * segDur;                              // 乱舞总时长（环绕窗口用）
        float orbitDur = danceTotal + 0.25f + 0.35f; // 环绕窗口：乱舞→收尾滑行→残影飞行（突进已改为瞬发，不占时长）

        // 蓄力完成、发动攻击：镜头交给环绕 BOSS 的广角圆周（不再跟玩家，消除高频换位带来的眩晕）
        // 环绕 0° 基准 = 发动点方位（BOSS→castPoint），转 n+0.5 圈后精确停在对称点=收尾点方位
        StartUltimateOrbit(ultCastBossPos, FlatDir(ultCastBossPos, castPoint), orbitDur);

        // 传送：本体直接出现在 BOSS 身前 ultApproachDist 处、面朝 BOSS，然后正常播完大招动画
        Quaternion danceRot = Quaternion.LookRotation(bossDir, Vector3.up);
        transform.SetPositionAndRotation(castPoint, danceRot);
        Debug.Log("[UltTp] 攻击帧开始→传送 BOSS快照 " + ultCastBossPos.ToString("F2") + " 身前 "
            + ultApproachDist.ToString("F2") + "m → 写入 " + castPoint.ToString("F2")
            + " | 同帧读回 " + transform.position.ToString("F2"));

        // 可选演出（默认关）：进入大招攻击帧就隐藏本体，只留环绕 BOSS 的残影当攻击主体
        if (ultHideModelDuringDance) SetUltModelVisible(false);

        // ===== 阶段 3：乱舞（16 段伤害；总时长 = 16×segDur = 3.6s 红线内）=====
        // 穿针线轨迹：每段一记直线穿越冲刺——从上段停点冲向 BOSS、距轴 ≈0.57m 掠过躯干、
        // 同方向继续冲到对侧停点才停（进/出距离 2m/5.5m 交替，长度不等）。
        // 停点方位每段旋转 (180°+22.5°)——16 段停点均布 360°，穿斩线像穿针线一样以 BOSS
        // 为中心交织（每段穿越角度不同）。到停点即原地转身面向 BOSS（转向压在起手首帧），
        // 再发起下一段穿越——往复循环。
        // 朝向：冲刺全程=穿越方向（进轴段正面朝 BOSS，出轴段顺动量甩尾）；挥砍在接近段
        // 触发（k≥0.3 拨帧挥 3 帧），伤害/火花在贴轴瞬间（k≥0.5）结算。
        // 停点=残影位置：半径 2m/5.5m 严格交替（保证穿越弦贴轴）、高度 内{0,0.8}/外{1.6,2.8}
        // ——15 张残影每 22.5° 一张环绕均布，相邻 ≈3.8m。首刀起点=发动瞬移点（面前 1m，不留影）；
        // 末段停点在发动侧 5.5m，收尾冲刺穿体直奔对称点。
        animator.speed = 0f; // 首段起手前先定格在蓄力收势
        float a4Damage = attack != null ? attack.GetDamage(4) : 0f;
        float stopStep = 180f + 360f / Mathf.Max(1, hitSegments - 1); // 每段停点方位旋转：对侧+22.5°
        var dmgable = ultTarget.GetComponentInChildren<Script.Base.Interface.Battle.IDamageable>();

        for (int i = 0; i < hitSegments; i++)
        {
            // 本段终点停点：方位 = 上段停点对侧再旋 22.5°；半径 2/5.5 严格交替（穿越弦贴轴保证）
            float exitBearing = 180f + stopStep * (i + 1);
            Vector3 exitDir = Quaternion.Euler(0f, exitBearing, 0f) * bossDir;
            bool exitInner = ((i + 1) % 2 == 1);
            float exitRadius = exitInner ? ultOrbitRadius : ultOrbitRadius + ultOrbitGap;
            Vector3 exitPos = ultCastBossPos + exitDir * exitRadius;
            exitPos.y = ultCastBossPos.y + (exitInner
                ? (((i + 1) / 2 % 2 == 0) ? 0f : 0.8f)
                : (((i + 1) / 2 % 2 == 0) ? 1.6f : 2.8f));

            // 起手：原地转成本段穿越方向（≈正面朝 BOSS），停点上留影（首刀起点=面前 1m 不留）
            Vector3 dashStart = transform.position;
            Vector3 dashFwd = exitPos - dashStart; dashFwd.y = 0f;
            if (dashFwd.sqrMagnitude > 0.001f)
                transform.rotation = Quaternion.LookRotation(dashFwd.normalized, Vector3.up);
            if (i > 0) CaptureDanceGhost(dashStart, i);

            // ——直线穿越冲刺：贴轴掠过 BOSS，同方向冲到对侧停点，接近时挥刀、贴轴结算
            bool swingFired = false, settled = false;
            float swingFireT = -1f;
            t = 0f;
            while (t < segDur)
            {
                t += Time.deltaTime;
                float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / segDur));
                Vector3 pos = Vector3.Lerp(dashStart, exitPos, k);
                transform.SetPositionAndRotation(pos, transform.rotation); // 直线冲刺朝向恒定

                if (!swingFired && k >= 0.3f)
                {
                    swingFired = true; // 接近 BOSS：拨帧挥 3 帧（0.143s 横跨穿越段）
                    swingFireT = t;
                    animator.Play("PowerAttack", 0, (65 + 3 * i) / 240f);
                    animator.speed = ultSwingSpeed;
                    // 乱舞每段短 whoosh（内部带 45ms 最小间隔节流，16 段不会糊成一片）
                    var ultAudio = Script.Audio.AudioManager.Get();
                    if (ultAudio != null) ultAudio.PlayUltimateWhoosh();
                }
                if (swingFired && t - swingFireT >= swingDur)
                    animator.speed = 0f; // 3 帧挥完即收刀定格（甩尾段不再摆刀）
                if (!settled && k >= 0.5f)
                {
                    settled = true; // 贴轴瞬间：结算+火花（刀落在 BOSS 身上）
                    float segDmg = ultSegFlatDamage > 0f ? ultSegFlatDamage : a4Damage * ultSegDamageRatio;
                    if (will != null && will.CanBurst()) segDmg *= 1f + will.burstAttackBuff / 100f;
                    if (dmgable != null) dmgable.TakeDamage(Mathf.RoundToInt(segDmg));
                    // 大招 16 段直接调 TakeDamage，不经过 CombatHandler ⇒ 命中音必须在这里补，
                    // 否则整段乱舞只有 whoosh 没有落刀声
                    var ultHitAudio = Script.Audio.AudioManager.Get();
                    if (ultHitAudio != null) ultHitAudio.PlayHitCut(true);
                    if (bossPoise != null) bossPoise.AddPoiseDamage(ultSegPoise);
                    if (hitVfx != null && hitVfx.SprayPrefabRef != null)
                    {
                        // 走 PlayerHitVFX 封装：颜色注入+六边形图案+抛物线（直接 Instantiate 会是默认白色）
                        Vector3 face = transform.position - ultCastBossPos; face.y = 0f;
                        if (face.sqrMagnitude < 0.001f) face = Vector3.back;
                        hitVfx.SpawnSparksAt(ultCastBossPos + Vector3.up * 1.2f, face.normalized);
                    }
                }
                yield return null;
            }
            animator.speed = 0f; // 收刀定格：下一段起手不挥刀

            // 本段残影轨迹线（2026-10-22 用户口径：「细线要刚好两两连着每一段残影」）：
            // 起点 = 本段起手处（=上一段落点，i>0 时刚在那里留了残影），
            // 终点 = 本段落点（=下一段起手处，下一张残影就落在这一点）。
            // 只连「两张残影之间」的段：首段起点（发动瞬移点）与末段落点不留影，那两段不画线。
            if (ultVfx != null && i >= 1 && i <= hitSegments - 2)
                ultVfx.AddTrajectorySegment(dashStart, transform.position);
        }

        // ===== 阶段 4：收尾（动画 117~240f @0.7x = 2.93s）=====
        const float finSpeed = 0.7f;
        animator.speed = finSpeed;
        float finStartTime = Time.time;
        float finAnimDuration = RemainingCurrentClipTime(finSpeed); // 从当前帧到 PowerAttack 收尾结束
        // 收尾特写/回位按“到动画结束还剩多久”分配，保证镜头回到正常视角时动画刚好收完；
        // 伤害统一放到镜头回归 + 动画结束之后结算（2026-10-23 用户口径）。
        float finTail = Mathf.Max(0f, finAnimDuration - 0.6f); // 0.25s 冲刺 + 0.35s 残影/转身
        float closeupDuration = Mathf.Max(ultCloseupTime, finTail * 0.55f);
        float returnDuration = Mathf.Max(ultReturnTime, finTail - closeupDuration);
        // 大招收尾音：主体落在“动画结束/镜头回归”那一拍，前奏提前 ultFinishIntroDuration
        StartCoroutine(PlayUltFinishAligned(finAnimDuration));
        if (ultHideModelDuringDance) SetUltModelVisible(true); // 收尾段本体回场
        // 落点 = 把"发动点 → 当时 BOSS"这条连线按同长延长到 BOSS 另一侧：
        // finisherPos = bossSnap + (bossSnap - castPos)，真中心对称，无额外下限（高度锚定 BOSS 地面）。
        Vector3 finisherPos = castDist > 0.001f
            ? ultCastBossPos + line
            : ultCastBossPos + transform.forward * ultApproachDist;
        finisherPos.y = ultCastBossPos.y;
        // 收尾冲刺：背后锚点 → 对称点，朝向=前进方向（纯向前，禁倒退）；到点后在钉位期转身对 BOSS
        t = 0f;
        Vector3 finStart = transform.position;
        Vector3 finFwd = finisherPos - finStart; finFwd.y = 0f;
        Quaternion finFace = finFwd.sqrMagnitude > 0.001f
            ? Quaternion.LookRotation(finFwd.normalized, Vector3.up) : transform.rotation;
        while (t < 0.25f)
        {
            t += Time.deltaTime;
            transform.SetPositionAndRotation(
                Vector3.Lerp(finStart, finisherPos, Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.25f))),
                finFace);
            yield return null;
        }

        // 残影全部冲向 BOSS（0.35s）。BOSS 的受击动画由 ReleaseSuppression 在解除压制时统一播放，
        // 这里不再 CrossFade（压制期间 Animator 是停机状态，切状态无意义且会污染释放后的起点）。
        if (ghostTrail != null)
            ghostTrail.ReleaseAllToTarget(ultCastBossPos + Vector3.up * 1.2f, 0.35f);
        // 钉住对称点：前 0.12s 从前进朝向原地转身对 BOSS（转身不产生位移），之后保持对 BOSS 收尾
        Vector3 finBossFace = ultCastBossPos - finisherPos; finBossFace.y = 0f;
        Quaternion finBossRot = finBossFace.sqrMagnitude > 0.001f
            ? Quaternion.LookRotation(finBossFace.normalized, Vector3.up) : finFace;
        t = 0f;
        while (t < 0.35f)
        {
            t += Time.deltaTime;
            float finTurnK = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.12f));
            transform.SetPositionAndRotation(finisherPos, Quaternion.Slerp(finFace, finBossRot, finTurnK));
            yield return null;
        }

        // 收尾大伤害/削韧/顿帧/收尾音统一延后到「动画播完 + 镜头回到正常视角」之后结算（见文件末尾）。

        // ===== 收尾特写：环绕已停在对称点方位（=玩家背后），大伤害瞬间推近景 =====
        ultOrbitActive = false;
        if (ultCamGo != null)
        {
            Transform ct = ultCamGo.transform;
            Vector3 poseFrom = ct.position;
            float fovFrom = ultVcam != null ? ultVcam.m_Lens.FieldOfView : ultBaseFov;
            t = 0f;
            while (t < closeupDuration)
            {
                t += Time.deltaTime;
                float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / Mathf.Max(0.01f, closeupDuration)));
                transform.position = finisherPos;
                Vector3 off = Quaternion.AngleAxis(-ultCloseupYaw, Vector3.up) * -transform.forward;
                Vector3 want = finisherPos + off * ultCloseupDist + Vector3.up * ultCloseupHeight;
                ct.position = Vector3.Lerp(poseFrom, want, k);
                ct.LookAt(finisherPos + Vector3.up * 1.2f);
                SetUltFov(Mathf.Lerp(fovFrom, ultCloseupFov, k));
                yield return null;
            }

            // ===== 回正常视角：逐步贴合 FreeLook 实时机位，重合后 0 跳变交还 =====
            // FreeLook 轴先钉到"玩家背后+中位俯仰"、Proxy 吸附玩家（清瞬移滞后），
            // 回位期间 ultCam 每帧向 FreeLook 的真实轨道机位 Lerp（位置/朝向/FOV 三重贴合），
            // 重合后交还（起点=终点），随即恢复操控
            if (ultFreeLook != null)
            {
                Vector3 backDir = -transform.forward; backDir.y = 0f;
                if (backDir.sqrMagnitude > 0.001f)
                    ultFreeLook.m_XAxis.Value = Vector3.SignedAngle(Vector3.back, backDir.normalized, Vector3.up);
                ultFreeLook.m_YAxis.Value = 0.5f;
                if (ultFreeLook.Follow != null)
                {
                    var proxy = ultFreeLook.Follow.GetComponent<CameraFollowProxy>();
                    if (proxy != null) proxy.SnapToPlayer();
                }
            }
            Vector3 lookFrom = finisherPos + Vector3.up * 1.2f;
            poseFrom = ct.position;
            fovFrom = ultVcam != null ? ultVcam.m_Lens.FieldOfView : ultBaseFov;
            float returnFov = ultFreeLook != null ? ultFreeLook.m_Lens.FieldOfView : ultBaseFov;
            t = 0f;
            while (t < returnDuration)
            {
                t += Time.deltaTime;
                float k = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / Mathf.Max(0.01f, returnDuration)));
                transform.position = finisherPos;
                // 每帧重算 FreeLook 实时轨道机位（Proxy 可能仍在轻微滑动，动态贴合直到重合）
                Vector3 want = ultFreeLook != null ? FreeLookCamPos(ultFreeLook)
                    : finisherPos - transform.forward * 5f + Vector3.up * 3f;
                ct.position = Vector3.Lerp(poseFrom, want, k);
                Vector3 lookTo = ultFreeLook != null && ultFreeLook.LookAt != null ? ultFreeLook.LookAt.position : lookFrom;
                ct.LookAt(Vector3.Lerp(lookFrom, lookTo, k));
                SetUltFov(Mathf.Lerp(fovFrom, returnFov, k));
                yield return null;
            }

            // 交还：Brain 用默认 EaseInOut blend 接管——起点(ultCam 重合位)与终点(FreeLook 机位)
            // 几乎一致，贴合公式若有微小偏差也由 blend 平滑兜底
            Destroy(ultCamGo);
            ultCamGo = null;
            ultVcam = null;
            if (ultCamInput != null) ultCamInput.enabled = true; // 已回到正常视角，交还视角操控
        }
        else
        {
            yield return new WaitForSeconds(0.8f);
        }

        // 镜头可能先回位、动画后收完；统一等“两者都结束”再结算（用户口径：动画彻底结束 + 镜头回归正常）
        float finElapsed = Time.time - finStartTime;
        if (finElapsed < finAnimDuration)
            yield return new WaitForSeconds(finAnimDuration - finElapsed);

        // ===== 收尾大伤害：动画彻底结束、镜头已回正常视角的这一拍 =====
        float finDmg = ultFinisherFlatDamage > 0f ? ultFinisherFlatDamage : a4Damage * ultFinisherDamageRatio;
        if (will != null && will.CanBurst()) finDmg *= 1f + will.burstAttackBuff / 100f;
        var finDmgable = ultTarget.GetComponentInChildren<Script.Base.Interface.Battle.IDamageable>();
        if (finDmgable != null) finDmgable.TakeDamage(Mathf.RoundToInt(finDmg));
        if (bossPoise != null) bossPoise.AddPoiseDamage(ultFinisherPoise);
        if (HitstopManager.Instance != null) HitstopManager.Instance.TriggerHitstop(0.15f);
        var ultAudioEnd = Script.Audio.AudioManager.Get();
        if (ultAudioEnd != null) ultAudioEnd.EndUltimateAudio();
        Debug.Log("[Ultimate] 收尾大伤害 " + Mathf.RoundToInt(finDmg) + " + 削韧 " + ultFinisherPoise
            + "（动画结束 t=" + finAnimDuration.ToString("F2") + "s）");

        transform.position = finisherPos; // 交还控制前最后钉位：结束点必在发动点的中心对称位置
        Debug.Log("[UltPos] 发动点(按R) " + ultCastPos.ToString("F2") + " → 结束点 " + finisherPos.ToString("F2")
            + "（BOSS快照 " + ultCastBossPos.ToString("F2") + " 突进落点 " + castPoint.ToString("F2")
            + " 连线长 " + castDist.ToString("F2") + "→收尾距 " + FlatDist(ultCastBossPos, finisherPos).ToString("F2") + "）");
        SetUltModelVisible(true);
        SetHurtboxEnabled(true);
        if (ultFreeLook != null)
        {
            var camReset = ultFreeLook.GetComponent<PlayerCameraReset>();
            if (camReset != null) camReset.enabled = true; // 恢复锁定取景修正器（BOSS 此时在画面中心，不会误修正）
        }
        if (ultBossAI != null) ultBossAI.SetPerformancePassThrough(false); // 恢复阻挡源（BOSS CC/Blocker/胶囊/碰撞对）
        UnlockUltimateMovement(); // 钉完位再交还：重力/阻挡/移动一恢复就不再改写结束点
        animator.speed = 1f;
        if (animator != null) animator.CrossFade("Locomotion", 0.1f); // 先切走，PowerAttack 不再评估位置
        animator.applyRootMotion = ultRootMotionPrev; // 切到 Locomotion 后再恢复：Locomotion 的 root motion 是增量，从钉位点起步
        isUltimate = false;
        BattleLog.Mark("ULT_END", "演出结束");   // 探针：大招收尾
        var ultAudioSafe = Script.Audio.AudioManager.Get();
        if (ultAudioSafe != null) ultAudioSafe.EndUltimateAudio(); // 幂等兜底（正常已在尾段伤害处结束）
        if (attack != null) attack.SetAttacking(false);
        if (ultBossAI != null) ultBossAI.ReleaseSuppression(); // BOSS 压制释放，失衡倒计时恢复
        Debug.Log("[Ultimate] 结束，回归正常控制");
    }
}
