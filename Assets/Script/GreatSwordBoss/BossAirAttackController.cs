using System.Collections;
using UnityEngine;
using Script.Base.BattleAttribute;

/// <summary>
/// BOSS 空中攻击（AirAttack）序列控制器 —— 挂在 BOSS 根（与 BossAIController 同物体）。
///
/// 职责（全部由脚本一处驱动，不给 5 段 clip 加动画事件、不在 controller 里连 transition）：
///   1. 时序编排：AirJump_Start → AirJump_Loop×3 →（AirAttack01 → AirAttack02）×2 → AirJump_Loop×2 → AirJump_End
///      归一化阈值按 120fps 定稿：01 在 37f 生成、71f 切 02；02 在 52f 生成、169f 收尾；总长 9.6667s。
///   2. 垂直驱动：BOOS 现有 OnAnimatorMove 把所有 root Y 清零（贴地由 GravityScript 负责），
///      所以腾空必须走"脚本垂直驱动 + 临时关 GravityScript"；动画只提供姿势（airHeight 默认 2.5m）。
///   3. 空中瞄准（极强力）：每帧只绕 Y 转向玩家（aimTurnSpeed 默认 720°/s），
///      并取 BossAIController 的旋转抑制令牌挡住动画 RootQ；每发生成瞬间再精确对齐一次。
///   4. 生成刀气：BossBladeProjectile（独立根 prefab，方向在生成瞬间锁死，之后不再追踪）。
///   5. 中断收口：死亡 / 大招压制 / 空中失衡 / 序列超时 → CancelImmediate，必须恢复重力、强韧度、旋转令牌，
///      并通知 BossAIController 释放发招锁（否则 AI 永久卡死）。
///   6. 第二轮追加：空中失衡（Falldown 倒地 → 垂直下落 → 起身；下落每帧推进、与受击动画解耦）、
///      起跳瞬间血条下方三色提示（到第二发剑刃生成时隐藏）。
///
/// 配置位置：GreatSword Boss → BossAirAttackController（可调值均在 Inspector）。
/// </summary>
public class BossAirAttackController : MonoBehaviour
{
    [Header("剑刃 Prefab")]
    [Tooltip("飞行刀气 prefab（留空 = Resources.Load<GameObject>(\"VFX/BossAirBlade\")）。配置位置：本组件 Inspector")]
    [SerializeField] private GameObject bladePrefab;
    [Tooltip("刀气生成锚点（可选，留空 = BOSS 根位置 + spawnHeight/spawnForward）")]
    [SerializeField] private Transform spawnAnchor;
    [Tooltip("生成点相对 BOSS 根的高度（米）")]
    [SerializeField] private float spawnHeight = 1.6f;
    [Tooltip("生成点相对 BOSS 根的前向距离（米）")]
    [SerializeField] private float spawnForward = 0.8f;

    [Header("腾空高度与升降")]
    [Tooltip("空中悬停高度（米，相对起跳点）：脚本垂直驱动，与动画 RootT.y 无关")]
    [SerializeField] private float airHeight = 3.5f;
    [Tooltip("上升时长（秒）：0=自动取 AirJump_Start 的最高点时刻（0.7x 下约 0.62s），与「到顶点就攻击」对齐")]
    [SerializeField] private float ascendDuration = 0f;
    [Tooltip("下降时长（秒）：0 = 与上升同速度（用 StartToApex，保证下落速度=上升速度）")]
    [SerializeField] private float descendDuration = 0f;
    [Tooltip("起跳时向后（远离玩家）位移的距离（米）：与上升同时进行，用来拉开距离。0=不后退。\n" +
             "2026-10-21 用户口径：5m → 8m（额外远离玩家 8m）。配置位置：GreatSword Boss → BossAirAttackController")]
    [SerializeField] private float airBackstepDistance = 8f;
    [Tooltip("向后位移与上升同时完成的时长（秒）：0=跟随上升时长（顶点时刻）")]
    [SerializeField] private float airBackstepDuration = 0f;
    [Tooltip("状态间过渡（CrossFade）时长（秒）：用户要求衔接至少 0.3s，保证攻击段之间顺滑不跳帧")]
    [SerializeField] private float transitionDuration = 0.3f;
    [Tooltip("起跳预告：在脚下生成一次竖直爆气（focus 的身体层 + 刺猬气柱，不放水平地面环——水平环会和刀气混淆）")]
    [SerializeField] private bool playGroundTelegraphOnBegin = true;

    [Header("空中瞄准（极强力）")]
    [Tooltip("空中只绕 Y 跟踪玩家的角速度（度/秒）。720 远比攻击期强瞄的 450 更「极强」")]
    [SerializeField] private float aimTurnSpeed = 720f;
    [Tooltip("瞄准点高度（米）：玩家根位置 + 此高度 = 剑刃生成时指向的目标点")]
    [SerializeField] private float playerAimHeight = 1.0f;

    [Header("空中强韧度")]
    [Tooltip("空中期间的强韧度（2026-10-22 用户定值 = 10）：玩家冲击力 > 本值才能打断空中动作。" +
             "玩家侧冲击力：普攻 0~1 / 突刺 3 / 大招演出不走打断判定 ⇒ 10 ＝ 空中动作打不断，" +
             "只有失衡(-1)/死亡/压制能中断。" +
             "⚠ 本值在场景 BossAirAttackController 上另有序列化值，改这里必须同步改场景（序列化值优先）；" +
             "本项目老坑：代码默认 99、场景却是 1 ⇒ 空中一直是「随便一刀就断」")]
    [SerializeField] private float airAttackToughness = 10f;

    [Header("刀波节奏（2026-10-20 用户要求：同屏只能有一个波）")]
    [Tooltip("上一发刀波消失后，至少再等多少秒才发下一发（用户要求 ≥0.5s）")]
    [SerializeField] private float bladeGapAfterClear = 0.3f;
    [Tooltip("刀波速度倍率（表「剑刃速度」× 此值，且保底不低于 3 m/s）：太快/太慢都影响单波节奏")]
    [SerializeField] private float bladeSpeedScale = 3f;
    [Tooltip("剑刃飞行速度（m/s）：>0 时直接用它；≤0 时按「到达节奏」自动反算（推荐）")]
    [SerializeField] private float bladeSpeed = 0f;
    [Tooltip("到达节奏（秒）：玩家每多少秒要接一枚波（用户口径 0.8s）")]
    [SerializeField] private float waveArrivalInterval = 0.9f;
    [Tooltip("反应窗口（秒）：两波之间留给玩家的反应时间（用户口径 0.3s）⇒ 飞行时长 = 0.8-0.3 = 0.5s，波速按距离反算")]
    [SerializeField] private float waveReactionWindow = 0.3f;
    [Tooltip("波速上限（m/s）：防穿透。>16m/s 时物理步长(0.02s)位移会超过命中球半径，波会从玩家身上穿过去（实测 28m/s 时四发全空）")]
    [SerializeField] private float maxWaveSpeed = 40f;

    [Header("表缺失兜底（BossSkills 未配 airAttack01/02 时用）")]
    [Tooltip("剑刃速度兜底（米/秒）")]
    [SerializeField] private float fallbackBladeSpeed = 22f;
    [Tooltip("剑刃宽度兜底（= 刀气根缩放；1 约等于原 prefab 直径 1.75m）")]
    [SerializeField] private float fallbackBladeWidth = 1.5f;
    [Tooltip("剑刃伤害兜底（未配置表时默认 20）")]
    [SerializeField] private int fallbackBladeDamage = 20;
    [Tooltip("格挡穿甲伤害兜底（未配置表时默认 7）：玩家格挡成功仍扣的血，只出受伤红边、不播受击")]
    [SerializeField] private int fallbackBladeChipDamage = 7;

    [Header("空中失衡（第二轮追加）")]
    [Tooltip("（已废弃，保留占位）空中失衡下落改为按倒地动画时长推进：躺平那一刻正好落地")]
    [SerializeField] private float airFallSpeed = 3f;

    [Header("看门狗 / 调试")]
    [Tooltip("序列超时上限（秒）：动画/事件异常导致卡住时强制落地收场（正常总长 9.6667s）")]
    [SerializeField] private float maxSequenceDuration = 12f;
    [Tooltip("Console 输出序列状态 / 归一化进度 / 生成时刻 / 高度（验收用）")]
    [SerializeField] private bool debugSequenceLog;

    // ===== Animator 状态哈希 =====
    // 2026-10-20：7 个空中状态已收进子状态机 "Base Layer.AirAttack"。
    // Play / CrossFade 必须用「全路径 hash」（短名 hash 进不去子状态机内的状态）；
    // 状态检测（GetCurrentAnimatorStateInfo.shortNameHash）仍用短名 hash。
    private static readonly int AirJumpStartPath = Animator.StringToHash("Base Layer.AirAttack.AirJump_Start");
    private static readonly int AirJumpLoopPath = Animator.StringToHash("Base Layer.AirAttack.AirJump_Loop");
    private static readonly int AirJumpEndPath = Animator.StringToHash("Base Layer.AirAttack.AirJump_End");
    private static readonly int AirAttack01Path = Animator.StringToHash("Base Layer.AirAttack.AirAttack01");
    private static readonly int AirAttack02Path = Animator.StringToHash("Base Layer.AirAttack.AirAttack02");
    private static readonly int AirFalldownStartPath = Animator.StringToHash("Base Layer.AirAttack.AirFalldown_Start");
    private static readonly int AirFalldownEndPath = Animator.StringToHash("Base Layer.AirAttack.AirFalldown_End");

    private static readonly int AirJumpStartHash = Animator.StringToHash("AirJump_Start");
    private static readonly int AirJumpLoopHash = Animator.StringToHash("AirJump_Loop");
    private static readonly int AirJumpEndHash = Animator.StringToHash("AirJump_End");
    private static readonly int AirAttack01Hash = Animator.StringToHash("AirAttack01");
    private static readonly int AirAttack02Hash = Animator.StringToHash("AirAttack02");
    private static readonly int AirFalldownStartHash = Animator.StringToHash("AirFalldown_Start");
    private static readonly int AirFalldownEndHash = Animator.StringToHash("AirFalldown_End");
    private static readonly int SlowWalkLeftHash = Animator.StringToHash("SlowWalk_Left");
    private static readonly int IdleHash = Animator.StringToHash("Idle");
    private static readonly int HitStateShort = Animator.StringToHash("Hit");
    private static readonly int HitBStateShort = Animator.StringToHash("HitB");
    private static readonly int HitLStateShort = Animator.StringToHash("HitL");
    private static readonly int HitRStateShort = Animator.StringToHash("HitR");

    // ===== 120fps 帧号 → 归一化（唯一自洽口径，见任务书附录 A） =====
    private const float N01_SPAWN = 37f / 144f;   // 0.256944
    private const float N02_SPAWN = 52f / 176f;   // 0.295455

    // ===== 动画速度与各段时长（2026-10-20 用户要求：空中动画统一 0.7x） =====
    // ⚠ AnimSpeed 必须与 BossAI.controller 里 7 个状态的 speed 一致（当前均为 0.7）。
    private const float AnimSpeed = 1.4f;
    // 起跳动画（GreatSword_Jump_Start_Root）共 50 帧 @60fps：第 7 帧开始上升
    private const float StartClimbFrame = 7f;   // 起跳动画第 7 帧开始上升（50 帧 @60fps）
    private const float LandFalldownFrames = 14f;   // 落地后倒地动画先播 14 帧再起身
    private const float SpeedScale = 1f / AnimSpeed;   // 有效时长 = clip 时长 × SpeedScale

    private const float ClipStart = 50f / 60f;    // AirJump_Start 0.8333s
    private const float ClipLoop = 48f / 60f;     // AirJump_Loop  0.8s
    private const float ClipA1 = 120f / 120f;     // AirAttack01   1.2s
    private const float ClipA2 = 176f / 120f;     // AirAttack02   1.4667s
    private const float ClipEnd = 50f / 60f;      // AirJump_End   0.8333s

    // AirJump_Start 的 RootT.y 峰值在 clip 0.4333s（2026-10-20 解析 .anim 得到）：
    // 用户要求"抵达最高点就开始攻击"，所以只播到顶点，不播后半段的下落（那段落差 ~1.54m，很突兀）
    private const float ApexClipTime = 0.4333f;
    private const float StartToApex = ApexClipTime * SpeedScale;       // ≈0.619s

    private const float SegA1 = (71f / 120f) * ClipA1 * SpeedScale;    // 01 段 ≈0.845s
    private const float SegA2 = (169f / 176f) * ClipA2 * SpeedScale;   // 02 段 ≈2.012s
    private const float SegLoop = ClipLoop * SpeedScale;               // ≈1.143s
    private const float SegEnd = ClipEnd * SpeedScale;                 // ≈1.190s
    private const float ClipFalldownStart = 44f / 60f;                 // 倒地 0.7333s
    private const float ClipFalldownEnd = 90f / 60f;                   // 起身 1.5s
    private const float FalldownStartDuration = ClipFalldownStart * SpeedScale;  // 0.7x ≈1.048s
    private const float OffA1Spawn = N01_SPAWN * ClipA1 * SpeedScale;  // 01 生成 ≈0.440s
    private const float OffA2Spawn = N02_SPAWN * ClipA2 * SpeedScale;  // 02 生成 ≈0.619s

    // 2026-10-22 用户口径：Jump_Start 后先多播 1 次 Loop 再出招（给玩家更多反应时间）。
    private const int LoopCountAfterStart = 1;
    private const int LoopCountBeforeEnd = 1;   // 4 发结束后播一次 Loop 再下落
    // 总长 = 起跳→顶点 + 起跳后 Loop +（01+02）×2 + 收尾 Loop + End
    private const float TotalDuration = StartToApex + SegLoop * LoopCountAfterStart
        + (SegA1 + SegA2) * 2f + SegLoop * LoopCountBeforeEnd + SegEnd;

    // ===== 动画事件驱动发波（2026-10-20）=====
    // AirAttack01 clip 0.30s / AirAttack02 clip 0.45s 各有一个空 event，已命名 OnAirAttackWavePoint
    private const float WavePointTimeoutSlack = 0.35f;
    private bool wavePointFired;
    private float lastWaveSpawnTime = -999f;

    /// <summary>动画事件回调：攻击动画到"发波帧"时由 Animator 调用。</summary>
    public void OnAirAttackWavePoint()
    {
        wavePointFired = true;
        BattleLog.Mark("BOSS_BLADE_FIRE", "刀气发射");   // 探针：空中攻击发波帧
        if (debugSequenceLog) Debug.Log("[BossAirAttack] 动画事件 OnAirAttackWavePoint t=" + Time.time.ToString("0.000"));
    }

    /// <summary>等动画事件（超时兜底，避免动画事件丢失时卡死）。</summary>
    private IEnumerator WaitWavePoint(float timeout)
    {
        float t = Time.time;
        float limit = Mathf.Max(0.05f, timeout);
        while (!wavePointFired && airborne && Time.time - t < limit) yield return null;
        if (!wavePointFired && debugSequenceLog)
            Debug.LogWarning("[BossAirAttack] 等动画事件超时(" + limit.ToString("0.00") + "s)，按兜底时点发波");
    }

    // ===== 运行期引用 =====
    private Animator animator;
    private CharacterController controller;
    private GravityScript gravity;
    private BossToughness toughness;
    private Poise poise;
    private Health health;
    private BossAIController bossAI;
    private Transform player;

    // ===== 运行期状态 =====
    private BossSkillTable.SkillDef blade01;
    private BossSkillTable.SkillDef blade02;
    private Coroutine sequenceRoutine;
    private Coroutine climbRoutine;
    private Coroutine descendRoutine;
    private Coroutine backstepRoutine;
    private Vector3 backstepDir;          // 起跳时"向后"的方向（远离玩家，在 Begin 时锁一次）
    private BossChargeWave focusWave;     // 起跳预告用的 focus 地面特效（同物体组件）
    private int rotationToken;
    private float groundY;
    private float sequenceStartTime;
    private bool airborne;
    private AirImbalanceStage imbalanceStage;
    private int bladesFired;
    private readonly System.Collections.Generic.List<BossBladeProjectile> liveBlades = new System.Collections.Generic.List<BossBladeProjectile>();
    private bool warnedMissingPrefab;
    private bool warnedMissingTable;
    // 空中失衡：下落与倒地动画同步
    private bool imbalanceLanded;
    private float fallStartY;
    private float fallElapsed;
    private float fallDuration;
    private float imbalanceStartTime;
    private float imbalanceEntryHitGuardUntil;   // 触发失衡那一击的忽略窗口

    /// <summary>是否处于空中（BossAIController.OnAnimatorMove 据此早退，位移/旋转全部交给本控制器）。</summary>
    public bool IsAirborne { get { return airborne; } }

    /// <summary>空中失衡倒地/起身流程进行中（BossAIController 据此暂缓地面失衡序列）。</summary>
    public bool IsAirImbalanceActive { get { return imbalanceStage != AirImbalanceStage.None; } }

    private enum AirImbalanceStage
    {
        None = 0,
        Falldown,     // 倒地动画播放 / 保持末帧，垂直下落中
        Rising,       // 已落地，播起身
        HitOverride,  // 被玩家命中打断（Hit*），等它播完再回到倒地/起身
    }

    // ===================== 生命周期 =====================

    private void Awake()
    {
        CacheRefs();
    }

    private void Update()
    {
        if (!airborne && imbalanceStage == AirImbalanceStage.None) return;

        float dt = Time.deltaTime;

        // 死亡 / 压制自检（BossAIController 的收口是主路径，这里是兜底：组件被单独禁用/顺序异常时也要落地）
        if (health != null && (health.IsDead() || health.GetCurrentHealth() <= 0))
        {
            CancelImmediate("death");
            return;
        }
        if (bossAI != null && bossAI.IsSuppressed)
        {
            CancelImmediate("suppress");
            return;
        }

        if (imbalanceStage != AirImbalanceStage.None)
        {
            UpdateAirImbalance(dt);
            return;
        }

        // 序列看门狗：动画事件/状态异常时不得把 BOSS 永久留在空中
        if (Time.time - sequenceStartTime > maxSequenceDuration)
        {
            Debug.LogWarning("[BossAirAttack] 序列超时（" + maxSequenceDuration.ToString("0.0") + "s），强制落地收场");
            CancelImmediate("timeout");
            return;
        }

        TrackAim(dt);

        // 空中被打失衡：进入 Falldown 流程（不是立即落地，见任务书 §18.4）
        if (poise != null && poise.IsImbalanced) BeginAirImbalance();
    }

    private void OnDisable()
    {
        if (airborne || imbalanceStage != AirImbalanceStage.None) CancelImmediate("disable");
    }

    private void OnDestroy()
    {
        if (airborne || imbalanceStage != AirImbalanceStage.None) CancelImmediate("destroy");
    }

    private void CacheRefs()
    {
        if (animator == null) animator = GetComponent<Animator>();
        if (controller == null) controller = GetComponent<CharacterController>();
        if (gravity == null) gravity = GetComponent<GravityScript>();
        if (toughness == null) toughness = GetComponentInChildren<BossToughness>();
        if (poise == null) poise = GetComponentInChildren<Poise>();
        if (health == null) health = GetComponentInChildren<Health>();
        if (bossAI == null) bossAI = GetComponent<BossAIController>();
    }

    // ===================== 启动 / 序列 =====================

    /// <summary>
    /// 启动一次空中攻击。返回 false = 没有真正启动（调用方不得消费「只放一次」状态）。
    /// 参数 d01/d02 = BossSkills 表里 airAttack01/airAttack02 的两组剑刃参数（可为 null → 用代码兜底）。
    /// </summary>
    public bool Begin(BossSkillTable.SkillDef d01, BossSkillTable.SkillDef d02)
    {
        if (airborne || imbalanceStage != AirImbalanceStage.None)
        {
            Debug.LogWarning("[BossAirAttack] Begin 被拒绝：上一次空中攻击流程尚未收场");
            return false;
        }

        CacheRefs();
        if (animator == null)
        {
            Debug.LogError("[BossAirAttack] 缺少 Animator，无法释放空中攻击");
            return false;
        }
        if (health != null && health.IsDead())
        {
            return false;
        }

        blade01 = d01;
        blade02 = d02;
        if ((d01 == null || d02 == null) && !warnedMissingTable)
        {
            warnedMissingTable = true;
            Debug.LogWarning("[BossAirAttack] BossSkills 缺少 airAttack01/02 参数组，剑刃使用代码兜底值"
                + "（速度 " + fallbackBladeSpeed.ToString("0.#") + " / 宽度 " + fallbackBladeWidth.ToString("0.##")
                + " / 伤害 " + fallbackBladeDamage + "）");
        }

        groundY = transform.position.y;
        airborne = true;
        imbalanceStage = AirImbalanceStage.None;
        bladesFired = 0;
        liveBlades.Clear();
        sequenceStartTime = Time.time;

        // 空中期间：关重力（否则 GravityScript 每帧把 y 压回地面）+ 拉高强韧度 + 取旋转抑制令牌
        if (gravity != null) gravity.enabled = false;
        if (toughness != null) toughness.SetToughness(airAttackToughness);
        if (bossAI != null) rotationToken = bossAI.AcquireAnimRotationSuppress();

        // 起跳时"向后"方向：远离玩家（在 Begin 锁一次——之后空中瞄准会转 yaw，不能逐帧取 -forward）
        Transform target = ResolvePlayer();
        Vector3 away = target != null ? transform.position - target.position : -transform.forward * 5f;
        away.y = 0f;
        backstepDir = away.sqrMagnitude > 0.0001f ? away.normalized : -transform.forward;

        // 起跳预告：focus 地面圆环一次（2026-10-20 用户确认保留；只贴地）
        if (playGroundTelegraphOnBegin)
        {
            if (focusWave == null) focusWave = GetComponent<BossChargeWave>();
            if (focusWave != null) focusWave.PulseGroundOnce();
        }

        sequenceRoutine = StartCoroutine(SequenceRoutine());

        if (debugSequenceLog)
        {
            Debug.Log("[BossAirAttack] Begin：groundY=" + groundY.ToString("0.###")
                + " airHeight=" + airHeight.ToString("0.##")
                + " 剑刃01=" + DescribeBlade(blade01) + " 剑刃02=" + DescribeBlade(blade02));
        }
        return true;
    }

    /// <summary>
    /// 正式时序（2026-10-22）：AirJump_Start 只播到最高点 → AirJump_Loop×1（增加反应时间）
    /// →（01 37f/71f → 02 52f/169f）×2 → AirJump_Loop×1 → AirJump_End → 落地收场。
    /// 所有衔接 CrossFade ≥0.3s。
    /// </summary>
    private IEnumerator SequenceRoutine()
    {
        // 绝对时间调度（t0）：段内误差不累积；所有段时长已按 AnimSpeed 换算
        float t0 = Time.time;

        // 1) 起跳：只播到最高点（不播后半段下落），上升/后跳与动画并发
        float startStateAt = Time.time;
        yield return PlayState(AirJumpStartPath, AirJumpStartHash, transitionDuration);
        if (!airborne) yield break;
        // ★2026-10-20 用户口径：起跳动画播到**第 7 帧**才开始上升（之前一进状态就升，看着像"滑上去"）
        {
            // 第 7 帧对应时长 = 7/60s ÷ 动画播放速度（AirJump_Start 为 50 帧 @60fps）
            float frameSec = StartClimbFrame / 60f / Mathf.Max(0.1f, AnimSpeed);
            while (airborne && Time.time - startStateAt < frameSec) yield return null;
        }
        if (!airborne) yield break;
        // 上升时长：默认 1.0s（用户口径：3.5m 要像"跳上去"，不能一瞬到顶）；配置 >0 时用配置值
        float climbDur = ascendDuration > 0.01f
            ? ascendDuration
            : Mathf.Max(0.45f, StartToApex);
        climbRoutine = StartCoroutine(Climb(airHeight, climbDur));
        backstepRoutine = StartCoroutine(Backstep(airBackstepDistance,
            airBackstepDuration > 0.01f ? airBackstepDuration : climbDur));
        float phaseEnd = Time.time + climbDur;      // 到达顶点时刻（攻击阶段从这里开始）
        yield return WaitUntil(phaseEnd);
        if (!airborne) yield break;

        // 2) 起跳后先悬停 Loop×1：给玩家更多反应时间（2026-10-22 用户口径）
        float cursor = phaseEnd;
        for (int i = 0; i < LoopCountAfterStart; i++)
        {
            yield return PlayState(AirJumpLoopPath, AirJumpLoopHash, transitionDuration);
            if (!airborne) yield break;
            cursor += SegLoop;
            yield return WaitUntil(cursor);
            if (!airborne) yield break;
        }

        // 3) 两串「01 → 02」= 4 发剑刃
        // ★2026-10-20 用户口径：攻击必须**连续**；发波仍只由动画事件决定；节奏（0.9s）稍后再调。
        //   ⇒ 不再在"播动画之前"等门控（那会把动画卡住），门控只在发波瞬间做极短兜底（≤0.25s）。
        for (int chain = 0; chain < 2; chain++)
        {
            wavePointFired = false;
            yield return PlayState(AirAttack01Path, AirAttack01Hash, transitionDuration);
            if (!airborne) yield break;
            yield return WaitWavePoint(OffA1Spawn + WavePointTimeoutSlack);
            if (!airborne) yield break;
            yield return WaitGateBrief();
            if (!airborne) yield break;
            FireBlade(blade01, "airAttack01", N01_SPAWN, true);
            cursor += SegA1;
            yield return WaitUntil(cursor);           // 本段播完再进下一段 ⇒ 动画连续衔接
            if (!airborne) yield break;

            wavePointFired = false;
            yield return PlayState(AirAttack02Path, AirAttack02Hash, transitionDuration);
            if (!airborne) yield break;
            yield return WaitWavePoint(OffA2Spawn + WavePointTimeoutSlack);
            if (!airborne) yield break;
            yield return WaitGateBrief();
            if (!airborne) yield break;
            FireBlade(blade02, "airAttack02", N02_SPAWN, false);
            cursor += SegA2;
            yield return WaitUntil(cursor);
            if (!airborne) yield break;
        }

        // 4) 收尾悬停：Loop×1
        for (int i = 0; i < LoopCountBeforeEnd; i++)
        {
            yield return PlayState(AirJumpLoopPath, AirJumpLoopHash, transitionDuration);
            if (!airborne) yield break;
            cursor += SegLoop;
            yield return WaitUntil(cursor);
            if (!airborne) yield break;
        }

        // 5) 落地：下降与 End 动画并发
        yield return PlayState(AirJumpEndPath, AirJumpEndHash, transitionDuration);
        if (!airborne) yield break;
        // 下落速度与上升一致：上升在 StartToApex 内爬 airHeight，下落同样用 StartToApex
        descendRoutine = StartCoroutine(Descend(descendDuration > 0.01f ? descendDuration : climbDur));
        cursor += SegEnd;
        yield return WaitUntil(cursor);
        if (!airborne) yield break;
        yield return WaitLanded(1.5f);
        if (!airborne) yield break;

        // 未失衡：AirJump_End 本身就是正常落地，直接收场。
        // 只有空中失衡线（BeginAirImbalance/UpdateAirImbalance）才播 AirFalldown_Start→End 起身。
        if (debugSequenceLog)
        {
            Debug.Log("[BossAirAttack] 编排完成：实际总时长=" + (Time.time - t0).ToString("0.000")
                + "s（目标 " + TotalDuration.ToString("0.000") + "s）剑刃=" + bladesFired + " 发");
        }
        sequenceRoutine = null;
        Finish();
    }

    /// <summary>
    /// 切到子状态机内的状态并确认入站：CrossFade（≥transitionDuration）保证衔接顺滑；
    /// 失败重试 1 次，仍失败则中断收场。
    /// </summary>
    private IEnumerator PlayState(int pathHash, int shortHash, float crossFade)
    {
        if (animator == null || !airborne) yield break;
        if (crossFade > 0.01f) animator.CrossFadeInFixedTime(pathHash, crossFade, 0, 0f);
        else animator.Play(pathHash, 0, 0f);
        yield return null;
        if (CurrentHash() == shortHash || NextHash() == shortHash) yield break;

        if (crossFade > 0.01f) animator.CrossFadeInFixedTime(pathHash, crossFade, 0, 0f);
        else animator.Play(pathHash, 0, 0f);
        yield return null;
        if (CurrentHash() != shortHash && NextHash() != shortHash)
        {
            Debug.LogWarning("[BossAirAttack] 状态入站失败：" + StateName(shortHash));
            CancelImmediate("playFailed");
        }
    }

    /// <summary>等待到绝对时刻 absTime（逐帧比较 Time.time；已过则立即返回）。</summary>
    private IEnumerator WaitUntil(float absTime)
    {
        while (airborne && Time.time + 0.0005f < absTime) yield return null;
    }

    /// <summary>等待真正落地（y 降到起跳点）。Descend 协程异常时由它兜底，不影响收场。</summary>
    private IEnumerator WaitLanded(float timeout)
    {
        float deadline = Time.time + Mathf.Max(0.1f, timeout);
        while (airborne && Time.time < deadline)
        {
            if (transform.position.y <= groundY + 0.03f) yield break;
            yield return null;
        }
    }

    // ===================== 垂直驱动 =====================

    /// <summary>上升：与 AirJump_Start 并发，0.45s 内 SmoothStep 抬到 groundY+height。</summary>
    private IEnumerator Climb(float height, float duration)
    {
        float start = transform.position.y;
        float target = groundY + Mathf.Max(0f, height);
        float t = 0f;
        float dur = Mathf.Max(0.01f, duration);
        while (airborne && imbalanceStage == AirImbalanceStage.None && t < dur)
        {
            t += Time.deltaTime;
            float y = Mathf.SmoothStep(start, target, Mathf.Clamp01(t / dur));
            MoveY(y - transform.position.y);
            yield return null;
        }
        if (airborne && imbalanceStage == AirImbalanceStage.None) MoveY(target - transform.position.y);
        climbRoutine = null;
    }

    /// <summary>
    /// 起跳同时向后（远离玩家）位移：与 Climb 并发，时长默认同 ascendDuration。
    /// 方向在 Begin 锁死（backstepDir），不受空中瞄准转向影响；只推 XZ，Y 由 Climb 负责。
    /// </summary>
    private IEnumerator Backstep(float distance, float duration)
    {
        if (Mathf.Abs(distance) < 0.01f) yield break;
        float dur = Mathf.Max(0.01f, duration);
        float t = 0f;
        float moved = 0f;
        while (airborne && imbalanceStage == AirImbalanceStage.None && t < dur)
        {
            t += Time.deltaTime;
            float targetMoved = distance * Mathf.Clamp01(t / dur);
            float step = targetMoved - moved;
            moved = targetMoved;
            if (Mathf.Abs(step) > 0.0001f) MoveXZ(backstepDir * step);
            yield return null;
        }
        if (airborne && imbalanceStage == AirImbalanceStage.None)
        {
            float remain = distance - moved;
            if (Mathf.Abs(remain) > 0.0001f) MoveXZ(backstepDir * remain);
        }
        backstepRoutine = null;
    }

    /// <summary>下降：与 AirJump_End 并发，落到起跳高度并校正到 groundY。</summary>
    private IEnumerator Descend(float duration)
    {
        float start = transform.position.y;
        float t = 0f;
        float dur = Mathf.Max(0.01f, duration);
        while (airborne && imbalanceStage == AirImbalanceStage.None && t < dur)
        {
            t += Time.deltaTime;
            float y = Mathf.SmoothStep(start, groundY, Mathf.Clamp01(t / dur));
            MoveY(y - transform.position.y);
            yield return null;
        }
        if (airborne && imbalanceStage == AirImbalanceStage.None) MoveY(groundY - transform.position.y);
        descendRoutine = null;
    }

    /// <summary>只动 Y：优先走 CharacterController.Move（保留地面/碰撞检测），无 CC 时直改 transform。</summary>
    private void MoveY(float dy)
    {
        if (Mathf.Abs(dy) < 0.000001f) return;
        Vector3 delta = new Vector3(0f, dy, 0f);
        if (controller != null && controller.enabled && controller.gameObject.activeInHierarchy) controller.Move(delta);
        else transform.position += delta;
    }

    /// <summary>只动水平（XZ）：走 CharacterController.Move 让墙体/边界碰撞生效。</summary>
    private void MoveXZ(Vector3 delta)
    {
        delta.y = 0f;
        if (delta.sqrMagnitude < 0.0000001f) return;
        if (controller != null && controller.enabled && controller.gameObject.activeInHierarchy) controller.Move(delta);
        else transform.position += delta;
    }

    // ===================== 瞄准 =====================

    /// <summary>空中每帧只绕 Y 转向玩家（禁止 RotateTowards：180° 附近会带俯仰/侧倾）。</summary>
    private void TrackAim(float dt)
    {
        Transform target = ResolvePlayer();
        if (target == null) return;
        Vector3 d = target.position - transform.position;
        d.y = 0f;
        if (d.sqrMagnitude < 0.0001f) return;

        float targetYaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
        float cur = transform.eulerAngles.y;
        float delta = Mathf.DeltaAngle(cur, targetYaw);
        float step = Mathf.Max(0f, aimTurnSpeed) * dt;
        float yaw = Mathf.Abs(delta) <= step ? targetYaw : cur + Mathf.Sign(delta) * step;
        transform.rotation = Quaternion.Euler(0f, yaw, 0f);
    }

    private Transform ResolvePlayer()
    {
        if (player == null)
        {
            GameObject go = GameObject.FindGameObjectWithTag("Player");
            if (go != null) player = go.transform;
        }
        return player;
    }

    /// <summary>生成瞬间精确对准：BOSS 朝向 = 剑刃的水平飞行方向（残余误差兜底，验收 ≤3°）。</summary>
    private void SnapYawTo(Vector3 dir)
    {
        Vector3 flat = new Vector3(dir.x, 0f, dir.z);
        if (flat.sqrMagnitude < 0.0001f) return;
        transform.rotation = Quaternion.LookRotation(flat.normalized, Vector3.up);
    }

    // ===================== 生成剑刃 =====================

    /// <summary>
    /// 单波节奏门：等场上所有刀波消失，再等 bladeGapAfterClear 秒，才允许下一发。
    /// 目的：同屏永远只有一个波，玩家有反应时间（用户 2026-10-20 要求）。
    /// </summary>
    private IEnumerator WaitSingleWaveGate()
    {
        while (airborne)
        {
            PruneLiveBlades();
            // 兜底：扫描场景里是否还残留任何刀波（上一段序列遗留的波没登记在 liveBlades 里，会漏判导致同屏两个波）
            if (liveBlades.Count == 0 && !AnyBossBladeAlive()) break;
            yield return null;
        }
        if (!airborne) yield break;
        float gap = Mathf.Max(0f, bladeGapAfterClear);
        float t = Time.time;
        while (airborne && Time.time - t < gap) yield return null;
    }

    /// <summary>发波瞬间的极短门控兜底（≤0.25s）：正常情况下上一发波早已消失 ⇒ 不卡动画，保证攻击连续。</summary>
    private IEnumerator WaitGateBrief()
    {
        float t = Time.time;
        while (airborne && AnyBossBladeAlive() && Time.time - t < 0.25f) yield return null;
    }

    /// <summary>清掉已销毁的刀波引用；已被玩家反弹的波算玩家攻击，不占"同屏单波"名额。</summary>
    private void PruneLiveBlades()
    {
        for (int i = liveBlades.Count - 1; i >= 0; i--)
        {
            if (liveBlades[i] == null || liveBlades[i].IsReflected) liveBlades.RemoveAt(i);
        }
    }

    /// <summary>场上是否还有"BOSS 的"刀波（反弹绿波不计）。</summary>
    private bool AnyBossBladeAlive()
    {
        UnityEngine.Object[] all = UnityEngine.Object.FindObjectsOfType(typeof(BossBladeProjectile));
        for (int i = 0; i < all.Length; i++)
        {
            BossBladeProjectile b = all[i] as BossBladeProjectile;
            if (b != null && !b.IsReflected) return true;
        }
        return false;
    }

    /// <param name="verticalWave">true=竖向波（01）；false=横向波（02）</param>
    private void FireBlade(BossSkillTable.SkillDef def, string id, float normalized, bool verticalWave)
    {
        GameObject prefab = ResolveBladePrefab();
        if (prefab == null) return;

        Transform target = ResolvePlayer();
        Vector3 spawn = spawnAnchor != null
            ? spawnAnchor.position
            : transform.position + Vector3.up * spawnHeight + transform.forward * spawnForward;
        Vector3 aim = target != null
            ? target.position + Vector3.up * playerAimHeight
            : spawn + transform.forward * 6f;
        Vector3 dir = aim - spawn;
        if (dir.sqrMagnitude < 0.0001f) dir = transform.forward;
        dir.Normalize();
        SnapYawTo(dir);

        float tableSpeed = def != null ? def.bladeSpeed : fallbackBladeSpeed;
        float spd;
        if (bladeSpeed > 0.01f)
        {
            spd = Mathf.Max(3f, bladeSpeed);
        }
        else
        {
            // 用户口径：每 0.8s 到一枚波，其中 0.3s 是给玩家的反应窗口 ⇒ 飞行时长 = 0.8-0.3 = 0.5s
            // 波速 = 实际距离 / 飞行时长（距离每发都变，所以速度按距离反算，节奏才稳定）
            float flight = Mathf.Clamp(waveArrivalInterval - waveReactionWindow, 0.15f, 5f);
            float dist = Vector3.Distance(spawn, aim);
            spd = Mathf.Max(3f, dist / flight);
            spd = Mathf.Min(spd, Mathf.Max(3f, maxWaveSpeed));   // 限速防穿透
        }
        float width = def != null ? def.bladeWidth : fallbackBladeWidth;
        int dmg = def != null ? def.bladeDamage : fallbackBladeDamage;
        // 穿甲：玩家格挡成功仍扣的那份血（BossSkills「格挡穿甲伤害」）
        int chip = def != null ? def.bladeChipDamage : fallbackBladeChipDamage;

        GameObject go = Instantiate(prefab, spawn, Quaternion.LookRotation(dir, Vector3.up), null);
        BossBladeProjectile proj = go.GetComponent<BossBladeProjectile>();
        if (proj != null)
        {
            proj.Init(gameObject, dir, spd, width, dmg, verticalWave, chip);
            liveBlades.Add(proj);
        }

        // 刀波音（BossBladeWave.WAV）：每"发"一枚波响一次（用户口径：这是空中攻击发出刀波的声音）
        var bladeSfx = Script.Audio.AudioManager.Get();
        if (bladeSfx != null) bladeSfx.PlayBossBladeWave();

        lastWaveSpawnTime = Time.time;
        bladesFired++;
        if (debugSequenceLog)
        {
            Debug.Log("[BossAirAttack] 生成剑刃 #" + bladesFired + " " + id
                + " t=" + Time.time.ToString("0.000")
                + " state=" + StateName(CurrentHash()) + " norm=" + normalized.ToString("0.000")
                + " spawn=" + spawn.ToString("0.00") + " dir=" + dir.ToString("0.000")
                + " speed=" + spd.ToString("0.#") + " width=" + width.ToString("0.##") + " dmg=" + dmg
                + " 格挡穿甲=" + chip
                + " 朝向=" + (verticalWave ? "竖向波" : "横向波")
                + " 高度=" + (transform.position.y - groundY).ToString("0.00"));
        }
    }

    private GameObject ResolveBladePrefab()
    {
        if (bladePrefab == null) bladePrefab = Resources.Load<GameObject>("VFX/BossAirBlade");
        if (bladePrefab == null && !warnedMissingPrefab)
        {
            warnedMissingPrefab = true;
            Debug.LogError("[BossAirAttack] 未配置 bladePrefab，且 Resources/VFX/BossAirBlade 加载失败 —— 空中攻击不会发射剑刃");
        }
        return bladePrefab;
    }

    // ===================== 空中失衡（第二轮追加） =====================

    /// <summary>
    /// 空中被打失衡：停剑刃序列（不再发剑刃）、停瞄准，airborne 保持 true，播 Falldown_Start 倒地，
    /// 之后每帧垂直下落（Update 驱动，见 UpdateAirImbalance）。
    /// </summary>
    public void BeginAirImbalance()
    {
        if (!airborne || imbalanceStage != AirImbalanceStage.None) return;

        imbalanceStage = AirImbalanceStage.Falldown;
        imbalanceLanded = false;
        fallStartY = transform.position.y;
        fallElapsed = 0f;
        // 下落时长 = 倒地动画时长（0.7x）：动画播完（完全躺下）的那一刻正好落地（用户 2026-10-20 要求）
        fallDuration = Mathf.Max(0.15f, FalldownStartDuration);
        imbalanceStartTime = Time.time;
        // 触发失衡的那一击不播 Hit 反应，否则会立刻盖掉倒地动画（看起来"没有倒地动画"）
        imbalanceEntryHitGuardUntil = Time.time + 0.25f;

        if (sequenceRoutine != null)
        {
            StopCoroutine(sequenceRoutine);
            sequenceRoutine = null;
        }
        // 上升途中被打断：停掉升降协程（它们内部也检查 airborne/imbalanceStage，双保险）
        if (climbRoutine != null)
        {
            StopCoroutine(climbRoutine);
            climbRoutine = null;
        }
        if (backstepRoutine != null)
        {
            StopCoroutine(backstepRoutine);
            backstepRoutine = null;
        }
        if (descendRoutine != null)
        {
            StopCoroutine(descendRoutine);
            descendRoutine = null;
        }
        if (animator != null) animator.CrossFadeInFixedTime(AirFalldownStartPath, transitionDuration, 0, 0f);

        if (debugSequenceLog)
        {
            Debug.Log("[BossAirAttack] 空中失衡：停发剑刃，播 AirFalldown_Start（下落时长=" + fallDuration.ToString("0.00")
                + "s = 倒地动画时长，躺平即落地），高度=" + (transform.position.y - groundY).ToString("0.00"));
        }
    }

    /// <summary>
    /// 失衡触发那一击：返回 true = 这一下不播 Hit 反应，让倒地动画播出来。
    /// 只在触发后 0.25s 内有效（之后的受击照常覆盖）。
    /// </summary>
    public bool ConsumeImbalanceEntryHit()
    {
        if (Time.time > imbalanceEntryHitGuardUntil) return false;
        imbalanceEntryHitGuardUntil = 0f;
        return true;
    }

    /// <summary>
    /// 空中失衡每帧推进：① 垂直下落（不受动画/受击阻塞——logicprobe A9 的设计约束）
    /// ② 落地后播起身 ③ 受击覆盖（等 Hit* 播完再回到倒地末帧/起身）④ 起身播完收场。
    /// </summary>
    private void UpdateAirImbalance(float dt)
    {
        // ① 下落：按时间推进（与动画/受击解耦）——倒地动画播完（完全躺下）的那一刻正好落地
        if (!imbalanceLanded)
        {
            fallElapsed += dt;
            float k = fallDuration > 0.0001f ? Mathf.Clamp01(fallElapsed / fallDuration) : 1f;
            float targetY = Mathf.Lerp(fallStartY, groundY, k);
            MoveY(targetY - transform.position.y);
            if (k >= 1f)
            {
                imbalanceLanded = true;
                MoveY(groundY - transform.position.y);
                if (debugSequenceLog) Debug.Log("[BossAirAttack] 空中失衡落地（倒地动画同时播完）");
            }
        }

        int cur = CurrentHash();
        int nxt = NextHash();
        // 过渡中也算"在倒地"——CrossFade 刚起的 1~2 帧 current 还是旧攻击态，不能误判成受击
        bool inFalldownState = cur == AirFalldownStartHash || cur == AirFalldownEndHash
                               || nxt == AirFalldownStartHash || nxt == AirFalldownEndHash;

        // 兜底 ①：失衡窗口已经结束（Poise 不再失衡）→ 立刻落地并播起身，收场交还 AI
        if (airborne && poise != null && !poise.IsImbalanced
            && imbalanceStage != AirImbalanceStage.Rising)
        {
            if (!imbalanceLanded)
            {
                MoveY(groundY - transform.position.y);
                imbalanceLanded = true;
            }
            imbalanceStage = AirImbalanceStage.Rising;
            if (animator != null) animator.CrossFadeInFixedTime(AirFalldownEndPath, transitionDuration, 0, 0f);
            if (debugSequenceLog) Debug.Log("[BossAirAttack] 失衡窗口已结束 → 强制落地并起身");
            return;
        }

        // 兜底 ②：整个空中失衡超过看门狗时长（受击/动画异常）→ 直接收场
        if (airborne && Time.time - imbalanceStartTime > 9f)
        {
            Debug.LogWarning("[BossAirAttack] 空中失衡超时（>9s），强制收场");
            CompleteAirImbalance();
            return;
        }

        // ② 受击覆盖：只有真的在 Hit* 状态才进入；等它播完再接回倒地/起身
        if (imbalanceStage == AirImbalanceStage.HitOverride)
        {
            bool hitDone = inFalldownState || cur == IdleHash;
            if (hitDone) ResumeAfterHit();
            return;
        }
        if (IsHitState(cur) && !inFalldownState)
        {
            imbalanceStage = AirImbalanceStage.HitOverride;
            if (debugSequenceLog) Debug.Log("[BossAirAttack] 空中失衡期受击覆盖，当前状态=" + StateName(cur));
            return;
        }
        if (!inFalldownState) return;   // 过渡中/其它状态：等倒地状态稳定，不做判定

        // ③ 已落地 → 播起身（倒地末帧停住后切 End）
        if (imbalanceLanded && imbalanceStage == AirImbalanceStage.Falldown)
        {
            imbalanceStage = AirImbalanceStage.Rising;
            if (animator != null) animator.CrossFadeInFixedTime(AirFalldownEndPath, transitionDuration, 0, 0f);
            if (debugSequenceLog) Debug.Log("[BossAirAttack] 落地且倒地播完 → 播 AirFalldown_End 起身");
            return;
        }

        // ④ 起身播完 → 收场
        if (imbalanceStage == AirImbalanceStage.Rising && cur == AirFalldownEndHash)
        {
            AnimatorStateInfo st = animator.GetCurrentAnimatorStateInfo(0);
            if (st.normalizedTime >= 1f - 0.001f)
            {
                CompleteAirImbalance();
            }
        }
    }

    /// <summary>受击播完后接回空中失衡流程：已落地 → 起身；未落地 → 按当前下落进度续播倒地。</summary>
    private void ResumeAfterHit()
    {
        if (imbalanceLanded)
        {
            imbalanceStage = AirImbalanceStage.Rising;
            if (animator != null) animator.CrossFadeInFixedTime(AirFalldownEndPath, transitionDuration, 0, 0f);
        }
        else
        {
            imbalanceStage = AirImbalanceStage.Falldown;
            float k = fallDuration > 0.0001f ? Mathf.Clamp01(fallElapsed / fallDuration) : 1f;
            if (animator != null) animator.Play(AirFalldownStartPath, 0, k);   // 从当前下落进度续播倒地
        }
        if (debugSequenceLog) Debug.Log("[BossAirAttack] 受击播完，接回空中失衡（landed=" + imbalanceLanded + "）");
    }

    /// <summary>空中失衡收场：恢复 Gravity/强韧度/旋转令牌，送回战斗慢步，交还 AI 失衡序列。</summary>
    private void CompleteAirImbalance()
    {
        imbalanceStage = AirImbalanceStage.None;
        airborne = false;
        imbalanceLanded = false;
        fallElapsed = 0f;
        RestoreResources();
        if (animator != null) animator.Play(SlowWalkLeftHash, 0, 0f);
        if (bossAI != null) bossAI.NotifyAirImbalanceLanded();
        if (debugSequenceLog) Debug.Log("[BossAirAttack] 空中失衡收场：已落地起身，交还失衡序列");
    }

    // ===================== 收口 =====================

    /// <summary>正常收场：落地 + 恢复资源 + 送回 SlowWalk + 释放 AI 发招锁。</summary>
    private void Finish()
    {
        airborne = false;
        imbalanceStage = AirImbalanceStage.None;

        // 落地校正：Finish 时 Descend/WaitLanded 已保证贴地，这里只兜底一次（不覆盖水平位置）
        MoveY(groundY - transform.position.y);

        RestoreResources();
        if (animator != null) animator.Play(SlowWalkLeftHash, 0, 0f);
        if (bossAI != null) bossAI.NotifyAirAttackEnded();

        if (debugSequenceLog)
        {
            Debug.Log("[BossAirAttack] Finish：落地收场，总时长=" + (Time.time - sequenceStartTime).ToString("0.000")
                + "s 剑刃=" + bladesFired + " 发");
        }
    }

    /// <summary>
    /// 中断收口（死亡/压制/失衡/超时/禁用）：
    /// 停协程、立刻落地、恢复 Gravity/强韧度/旋转令牌、隐藏提示，并释放 AI 发招锁。
    /// 「落地」不播 SlowWalk（让上层动画接管）；其余原因若当前仍停在 air 状态则送回 SlowWalk 交还 AI。
    /// </summary>
    public void CancelImmediate(string reason)
    {
        bool wasActive = airborne || imbalanceStage != AirImbalanceStage.None;
        if (!wasActive) return;

        imbalanceStage = AirImbalanceStage.None;
        airborne = false;
        imbalanceLanded = false;
        fallElapsed = 0f;
        bladesFired = 0;

        StopAllCoroutines();
        sequenceRoutine = null;
        climbRoutine = null;
        descendRoutine = null;

        // 立刻回到起跳高度（死亡/压制不播动画，交给上层表现；其余送回慢步）
        MoveY(groundY - transform.position.y);

        RestoreResources();

        // 死亡/压制/受击/空中失衡都不抢动画（由上层表现接管）；其它原因回到 SlowWalk 交还 AI
        bool playStance = reason != "death" && reason != "suppress" && reason != "disable"
                          && reason != "destroy" && reason != "imbalance" && reason != "hit";
        if (playStance && animator != null) animator.Play(SlowWalkLeftHash, 0, 0f);
        if (bossAI != null) bossAI.NotifyAirAttackEnded();

        if (debugSequenceLog || reason == "timeout" || reason == "playFailed")
        {
            Debug.Log("[BossAirAttack] 中断收口 reason=" + reason
                + "，已落地恢复到 groundY=" + groundY.ToString("0.###"));
        }
    }

    /// <summary>恢复空中期间临时改动的共享资源（重力/强韧度/旋转抑制令牌）。</summary>
    private void RestoreResources()
    {
        if (gravity != null && !gravity.enabled) gravity.enabled = true;
        // 强韧度按当前状态归位：空中那份覆盖值（airAttackToughness）撤销后，若还在失衡窗口内要归到失衡期值（默认 0），
        // 否则硬写 1 会让失衡尾巴里普攻打不断（2026-10-23 用户口径：失衡后任意普攻都能打断）。
        if (toughness != null) toughness.SyncToState(poise != null && poise.IsImbalanced);
        if (bossAI != null && rotationToken != 0)
        {
            bossAI.ReleaseAnimRotationSuppress(rotationToken);
            rotationToken = 0;
        }
    }

    // ===================== 小工具 =====================

    private int CurrentHash()
    {
        if (animator == null) return 0;
        return animator.GetCurrentAnimatorStateInfo(0).shortNameHash;
    }

    /// <summary>是否是四向受击状态（Hit/HitB/HitL/HitR）。</summary>
    private bool IsHitState(int h)
    {
        return h == HitStateShort || h == HitBStateShort || h == HitLStateShort || h == HitRStateShort;
    }

    /// <summary>正在过渡的目标状态短名 hash（无过渡时返回 0）。</summary>
    private int NextHash()
    {
        if (animator == null || !animator.IsInTransition(0)) return 0;
        return animator.GetNextAnimatorStateInfo(0).shortNameHash;
    }

    private static string StateName(int hash)
    {
        if (hash == 0) return "none";
        if (hash == AirJumpStartHash) return "AirJump_Start";
        if (hash == AirJumpLoopHash) return "AirJump_Loop";
        if (hash == AirJumpEndHash) return "AirJump_End";
        if (hash == AirAttack01Hash) return "AirAttack01";
        if (hash == AirAttack02Hash) return "AirAttack02";
        if (hash == AirFalldownStartHash) return "AirFalldown_Start";
        if (hash == AirFalldownEndHash) return "AirFalldown_End";
        if (hash == SlowWalkLeftHash) return "SlowWalk_Left";
        if (hash == IdleHash) return "Idle";
        return hash.ToString();
    }

    private static string DescribeBlade(BossSkillTable.SkillDef def)
    {
        if (def == null) return "(表缺省)";
        return "speed=" + def.bladeSpeed.ToString("0.#") + " width=" + def.bladeWidth.ToString("0.##")
            + " dmg=" + def.bladeDamage;
    }
}
