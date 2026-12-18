using Script.Base.Interface.Battle;
using UnityEngine;
using UnityEngine.InputSystem;

public class TargetingSystem : MonoBehaviour
{
    [Header("索敌范围设置")]
    [Tooltip("自动索敌检测距离")]
    [SerializeField] private float autoDetectRange = 25f;

    [Tooltip("超出此距离丢失目标")]
    [SerializeField] private float loseTargetRange = 35f;

    [Tooltip("自动索敌检测间隔（秒）")]
    [SerializeField] private float autoDetectInterval = 0.3f;

    // ==========================================================================================
    //  S4：目标选 / 保持 / 丢失（母本《交接提示词_3C相机框架重构.md》§四 S4，第 161–168 行）
    //    ① 采集 = 候选打分（屏幕内 + 距离 + 方位，三个权重都是占位参数）
    //    ② 保持 = 锁定期间不做周期性重选（本作只有一个敌人）
    //    ③ 丢失 = 超距 / 死亡或为空 / 连续不可见 lostTargetVisibleTime 秒（三选一即丢）
    //    ④ 丢失后 Acquire 冷却 acquireCooldown 秒，避免瞬间重锁
    //
    //  【为什么参数放本组件，而不是母本 §五 表头写的 CameraBrain】
    //    §四 S4 的采集/保持/丢失逻辑本来就全部在本组件里；CameraBrain 是**运行时补挂**的
    //    （新增 [SerializeField] 只吃代码默认值、场景不序列化），而本组件是**场景序列化**组件。
    //    参数跟着语义走，避免「目标系统读相机组件参数」造成的初始化顺序耦合与空引用。
    //    三个权重与两个时间都是**占位值**，本次不做任何手感取值（母本 §六明确延后）。
    // ==========================================================================================
    [Header("S4 目标选 / 保持 / 丢失（占位值，勿调优）")]
    [Tooltip("候选打分权重①【屏幕内】：目标越靠近屏幕中心该项越高（0 = 忽略屏幕位置）。\n" +
             "屏幕外 / 相机背后的候选【不参与采集】（硬门，见 ScoreCandidate 注释）——与丢失的" +
             "「连续不可见」条件对称，否则会出现 锁定→不可见丢失→冷却→又锁上 的振荡")]
    [SerializeField] private float onScreenWeight = 1f;

    [Tooltip("候选打分权重②【距离】：目标越近该项越高（按 autoDetectRange 归一化到 0..1）")]
    [SerializeField] private float distanceWeight = 1f;

    [Tooltip("候选打分权重③【方位】：目标越靠近相机水平视轴该项越高（水平夹角 / 180° 归一化到 0..1）")]
    [SerializeField] private float bearingWeight = 1f;

    [Tooltip("目标连续不可见多少秒后自动丢失（占位 1.0）。\n" +
             "可见 = 躯干锚点在相机前方且屏幕 NDC 在 ±1 内（与相机侧钳制/探针的屏幕判定同口径）。\n" +
             "≤ 0 表示关闭「连续不可见」这条丢失条件")]
    [SerializeField] private float lostTargetVisibleTime = 1f;

    [Tooltip("丢失目标后的 Acquire 冷却（秒，占位 0.5）：冷却期内【不自动重新采集】。\n" +
             "中键手动锁定与测试钩子 SetLockForTest 不受冷却限制——那是显式操作，不是「瞬间重锁」")]
    [SerializeField] private float acquireCooldown = 0.5f;

    [Tooltip("采集 / 丢失时打一条日志（含原因与打分），供脚本化验收与诊断审计")]
    [SerializeField] private bool logTargetEvents = true;

    [Header("锁定锚点")]
    [Tooltip("锁定锚点相对目标根的世界高度（米）。BOSS 视觉躯干中心≈1.6m，可运行时/Inspector 微调")]
    [SerializeField] private float lockPointFallbackHeight = 1.6f;
    [Tooltip("运行中是否跟随 Inspector 实时调整锚点高度（便于手动校准）")]
    [SerializeField] private bool liveAdjustLockHeight = true;

    /// <summary>
    /// 锁定锚点：目标的躯干位置（spine 骨骼；找不到时挂根+回退高度）。
    /// 相机取景与锁定图标用这个点——用根位置（脚底）会让取景垂直修正
    /// 与 Composer 注视高度互相拉扯（表现为相机周期性下弹再回弹）。
    /// </summary>
    public Transform LockPoint { get; private set; }

    public Transform CurrentTarget { get; private set; }
    public bool HasTarget => CurrentTarget != null;

    private bool hasAutoLocked;
    private TargetIndicator activeIndicator;
    private float autoDetectTimer;

    // ---- S4 状态 ----
    // 目标连续不可见累计时长（秒）。可见时清零；≥ lostTargetVisibleTime 判丢失。
    private float invisibleTimer;
    // 早于该时刻不自动采集（Time.time 口径）。丢失瞬间 = now + acquireCooldown。
    private float acquireCooldownUntil;
    // 屏幕量取用的相机缓存（Camera.main 带 tag 查找每帧调用有开销；被销毁时自动重取）。
    private Camera cachedCam;

    /// <summary>S4 诊断：当前目标连续不可见累计时长（秒）；无目标 = 0。</summary>
    public float InvisibleElapsed => invisibleTimer;

    /// <summary>S4 诊断：Acquire 冷却剩余时长（秒）；0 = 不在冷却。</summary>
    public float AcquireCooldownRemaining => Mathf.Max(0f, acquireCooldownUntil - Time.time);

    /// <summary>S4 诊断：「连续不可见」丢失阈值（秒）。</summary>
    public float LostTargetVisibleTime => lostTargetVisibleTime;

    /// <summary>S4 诊断：Acquire 冷却时长（秒）。</summary>
    public float AcquireCooldown => acquireCooldown;

    /// <summary>S4 诊断：当前目标是否可见（相机前方 且 屏幕 NDC ±1 内）；无目标 = false。</summary>
    public bool IsCurrentTargetVisible => HasTarget && IsVisible(CurrentTarget);

    private void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;

        // 实时校准锚点高度：Inspector 里改 lockPointFallbackHeight 立即生效
        if (liveAdjustLockHeight && HasTarget && LockPoint != null)
        {
            float parentScaleY = Mathf.Max(Mathf.Abs(CurrentTarget.lossyScale.y), 0.0001f);
            LockPoint.localPosition = new Vector3(0f, lockPointFallbackHeight / parentScaleY, 0f);
        }

        if (HasTarget)
        {
            // S4 第 2 条【保持】：锁定期间【不做周期性重选】——这里只判「保持还是丢失」。
            // 重构前用 hasAutoLocked 顺带表达了这件事（SetTarget 置 true）；
            // S4 把语义显式化：有目标就只走丢失判定，采集分支结构性不可能执行。
            TargetLossReason loss = EvaluateTargetLoss();
            if (loss != TargetLossReason.None)
            {
                LoseTarget(loss);
                return;
            }
        }
        else if (!hasAutoLocked && Time.time >= acquireCooldownUntil)
        {
            // S4 第 1 条【采集】：无目标 && 未被「已索敌」抑制 && 不在冷却 → 按打分选最优候选。
            // hasAutoLocked 的三处来源保持重构前语义：
            //   ① SetTarget 置 true（锁过一次就不再自动锁，直到丢失）；
            //   ② 中键手动解锁 / 测试台 SetLockForTest(false,true) 置 true ⇒ 之后不自动采集；
            //   ③ S4 丢失路径置 false ⇒ 冷却结束后允许重新采集。
            autoDetectTimer -= Time.deltaTime;
            if (autoDetectTimer <= 0f)
            {
                autoDetectTimer = autoDetectInterval;
                var best = SelectBestCandidate();
                if (best != null)
                    SetTarget(best, true);
            }
        }

        if (GameFlowController.GameplayInputAllowed
            && Mouse.current != null && Mouse.current.middleButton.wasPressedThisFrame)
            ToggleManualLock();
    }

    public void HandleMiddleClick(InputAction.CallbackContext ctx)
    {
        if (ctx.performed)
            ToggleManualLock();
    }

    /// <summary>
    /// 3C 测试模式（Debug3CTestMode）用：外部脚本强制设定锁定状态。
    /// 与正常的中键切换共用同一条 SetTarget / ClearTarget 路径，不改变正常流程。
    /// suppressAutoDetect=true 会置上"已自动索敌过"标志——测试期间贴近的 BOSS
    /// 否则会在 0.3s 内被自动锁上，自由相机段就采不到数据了。
    ///
    /// 【S4 语义】本钩子**不受 Acquire 冷却限制**（它是显式操作，不是自动重锁）；
    /// 但被本钩子置上的抑制标志会被 S4 的「丢失」路径清掉（丢失 ⇒ 允许重新采集），
    /// 所以在锁定段里目标连续不可见超过 lostTargetVisibleTime 时会解锁并可能自动重锁——
    /// 这是母本 §四 S4 第 3/4 条要求的行为，不是钩子语义被改。
    /// </summary>
    public void SetLockForTest(bool locked, bool suppressAutoDetect)
    {
        hasAutoLocked = suppressAutoDetect;
        if (locked)
        {
            if (HasTarget) return;
            var nearest = FindNearestEnemy(autoDetectRange);
            if (nearest != null) SetTarget(nearest, true);
        }
        else if (HasTarget)
        {
            ClearTarget();
        }
    }

    /// <summary>3C 测试模式用：读取"是否已自动索敌过"标志，供还原时写回原值。</summary>
    public bool HasAutoLockedForTest => hasAutoLocked;

    private void ToggleManualLock()
    {
        if (HasTarget)
        {
            ClearTarget();
        }
        else
        {
            var nearest = FindNearestEnemy(autoDetectRange);
            if (nearest != null)
                SetTarget(nearest, true);
        }
    }

    /// <summary>
    /// 最近敌人（重构前唯一的选择器）：<b>只给中键手动锁定与 3C 测试钩子用</b>，
    /// 自动采集已改为 S4 的 <see cref="SelectBestCandidate"/>（打分）。
    /// 刻意保持「只看距离、不看屏幕」——测试台要在任意机位下都能锁上 BOSS，
    /// 手动锁定也是玩家的显式意图（母本 §三.3/§三.4：不改测试钩子语义）。
    /// </summary>
    private Transform FindNearestEnemy(float maxRange)
    {
        var enemies = GameObject.FindGameObjectsWithTag("Enemy");
        if (enemies.Length == 0) return null;

        Transform nearest = null;
        float nearestSqrDist = maxRange * maxRange;

        foreach (var enemy in enemies)
        {
            if (enemy == null) continue;

            var damageable = enemy.GetComponentInChildren<IDamageable>();
            if (damageable == null || damageable.IsDead()) continue;

            float sqrDist = (enemy.transform.position - transform.position).sqrMagnitude;
            if (sqrDist < nearestSqrDist)
            {
                nearestSqrDist = sqrDist;
                nearest = enemy.transform;
            }
        }

        return nearest;
    }

    // ==========================================================================================
    //  S4：候选打分（采集用；母本 §四 S4 第 1 条）
    // ==========================================================================================

    /// <summary>
    /// S4 候选打分：<c>onScreenWeight·屏幕内项 + distanceWeight·距离项 + bearingWeight·方位项</c>。
    /// 三项都归一化到 [0,1]，分数越高越优先；三个权重都是**占位参数**（母本 §四 S4.1，未调优）。
    ///
    /// 【硬门】下列候选返回 <see cref="float.NegativeInfinity"/>、不参与采集：
    ///   ① 根位置距玩家 &gt; <c>autoDetectRange</c>（沿用重构前的测距口径）；
    ///   ② 躯干锚点在相机背后（<c>WorldToScreenPoint.z ≤ 0</c>）或屏幕 NDC 超 ±1。
    /// 屏幕门是**刻意**的：采集一个「不可见」的目标会立刻触发 S4 第 3 条的不可见丢失
    /// ⇒ 锁定/丢失/冷却三者来回振荡。这也与魂系「只能锁看得见的敌人」一致。
    /// </summary>
    public float ScoreCandidate(Transform candidate)
    {
        if (candidate == null) return float.NegativeInfinity;

        float sqrDist = (candidate.position - transform.position).sqrMagnitude;
        if (sqrDist > autoDetectRange * autoDetectRange) return float.NegativeInfinity;

        if (cachedCam == null) cachedCam = Camera.main;
        if (cachedCam == null) return float.NegativeInfinity;

        // ① 屏幕内项：必须屏内（硬门），越靠屏幕中心越高
        Vector3 anchor = GetLockPointWorldPosition(candidate);
        Vector3 sp = cachedCam.WorldToScreenPoint(anchor);
        if (sp.z <= 0f) return float.NegativeInfinity;
        float ndcX = (sp.x / Screen.width) * 2f - 1f;
        float ndcY = (sp.y / Screen.height) * 2f - 1f;
        if (Mathf.Abs(ndcX) > 1f || Mathf.Abs(ndcY) > 1f) return float.NegativeInfinity;
        float onScreenTerm = 1f - Mathf.Clamp01(Mathf.Max(Mathf.Abs(ndcX), Mathf.Abs(ndcY)));

        // ② 距离项：越近越高（按 autoDetectRange 归一化；硬门已保证 < autoDetectRange）
        float distanceTerm = 1f - Mathf.Clamp01(Mathf.Sqrt(sqrDist) / autoDetectRange);

        // ③ 方位项：与相机【水平】视轴的夹角越小越高（与 yaw 自动跟随同一水平面口径）
        Vector3 camFwd = cachedCam.transform.forward; camFwd.y = 0f;
        Vector3 toTarget = anchor - cachedCam.transform.position; toTarget.y = 0f;
        float bearingTerm = 0f;
        if (camFwd.sqrMagnitude > 1e-6f && toTarget.sqrMagnitude > 1e-6f)
            bearingTerm = 1f - Mathf.Clamp01(Vector3.Angle(camFwd, toTarget) / 180f);

        return onScreenWeight * onScreenTerm
             + distanceWeight * distanceTerm
             + bearingWeight * bearingTerm;
    }

    /// <summary>
    /// S4 自动采集：遍历所有 Enemy，剔除死亡 / 超距 / 不可见，取打分最高者。
    /// 只有一个敌人时打分不影响结果（本作就是单敌人），但接口按母本 §四 S4.1 保留。
    /// </summary>
    private Transform SelectBestCandidate()
    {
        var enemies = GameObject.FindGameObjectsWithTag("Enemy");
        if (enemies.Length == 0) return null;

        Transform best = null;
        float bestScore = float.NegativeInfinity;

        foreach (var enemy in enemies)
        {
            if (enemy == null) continue;

            var damageable = enemy.GetComponentInChildren<IDamageable>();
            if (damageable == null || damageable.IsDead()) continue;

            float score = ScoreCandidate(enemy.transform);
            if (score > bestScore)
            {
                bestScore = score;
                best = enemy.transform;
            }
        }

        if (best != null && logTargetEvents)
        {
            Debug.Log("[Targeting] 采集候选 " + best.name + " score=" + bestScore.ToString("F3")
                      + " @" + Time.time.ToString("F2"));
        }

        return best;
    }

    // ==========================================================================================
    //  S4：保持 / 丢失（母本 §四 S4 第 2、3、4 条）
    // ==========================================================================================

    /// <summary>S4 丢失原因（三选一即丢，母本 §四 S4.3）。</summary>
    private enum TargetLossReason
    {
        None = 0,
        /// <summary>目标死亡 / 目标被销毁 / 找不到 IDamageable。</summary>
        DeadOrNull = 1,
        /// <summary>目标根位置距玩家 &gt; loseTargetRange。</summary>
        OutOfRange = 2,
        /// <summary>连续不可见 ≥ lostTargetVisibleTime 秒。</summary>
        Invisible = 3
    }

    /// <summary>
    /// S4 保持/丢失判定：返回非 None = 本帧应丢失。
    /// 测距口径沿用重构前的 ValidateTarget（目标【根位置】到玩家的世界距离 &gt; loseTargetRange）；
    /// 「可见」口径 = 躯干锚点（<see cref="GetLockPointWorldPosition"/>）在相机前方且屏幕 NDC 在 ±1 内，
    /// 与相机侧 ApplyYawClamp / 探针的屏幕判定同一口径（S3 第 4 条的统一取景点）。
    /// </summary>
    private TargetLossReason EvaluateTargetLoss()
    {
        if (CurrentTarget == null) return TargetLossReason.DeadOrNull;

        var damageable = CurrentTarget.GetComponentInChildren<IDamageable>();
        if (damageable == null || damageable.IsDead()) return TargetLossReason.DeadOrNull;

        float sqrDist = (CurrentTarget.position - transform.position).sqrMagnitude;
        if (sqrDist > loseTargetRange * loseTargetRange) return TargetLossReason.OutOfRange;

        if (IsVisible(CurrentTarget))
        {
            invisibleTimer = 0f;
            return TargetLossReason.None;
        }

        invisibleTimer += Time.deltaTime;
        if (lostTargetVisibleTime > 0f && invisibleTimer >= lostTargetVisibleTime)
            return TargetLossReason.Invisible;

        return TargetLossReason.None;
    }

    /// <summary>
    /// S4 第 4 条：丢失后进入 <c>acquireCooldown</c> 冷却，冷却期内不自动重新采集（避免瞬间重锁）。
    /// 同时清掉「已自动索敌过」标志——重构前它一旦置位就永不复位，丢失后自动采集永远不会再跑
    /// （等于把「丢失」变成永久解除，而不是母本要的「冷却后可以重新采集」）。
    /// 只影响**自动**采集：中键与 <see cref="SetLockForTest"/> 是显式操作，不看冷却。
    /// </summary>
    private void LoseTarget(TargetLossReason reason)
    {
        string name = CurrentTarget != null ? CurrentTarget.name : "(null)";
        hasAutoLocked = false;
        acquireCooldownUntil = Time.time + Mathf.Max(0f, acquireCooldown);

        if (logTargetEvents)
        {
            Debug.Log("[Targeting] 丢失目标 " + name + " reason=" + reason
                      + " @" + Time.time.ToString("F2")
                      + " 冷却 " + acquireCooldown.ToString("F2") + "s");
        }

        ClearTarget();
    }

    /// <summary>
    /// S4 可见性判定：躯干锚点在相机前方（<c>WorldToScreenPoint.z &gt; 0</c>）
    /// 且屏幕 NDC 在 ±1 内（= 画面内）。与 <see cref="CameraDiagnosticProbe"/> 的屏幕口径一致。
    /// </summary>
    private bool IsVisible(Transform target)
    {
        if (target == null) return false;
        if (cachedCam == null) cachedCam = Camera.main;
        if (cachedCam == null) return false;

        Vector3 anchor = GetLockPointWorldPosition(target);
        Vector3 sp = cachedCam.WorldToScreenPoint(anchor);
        if (sp.z <= 0f) return false;

        float ndcX = (sp.x / Screen.width) * 2f - 1f;
        float ndcY = (sp.y / Screen.height) * 2f - 1f;
        return Mathf.Abs(ndcX) <= 1f && Mathf.Abs(ndcY) <= 1f;
    }

    private void SetTarget(Transform target, bool manual)
    {
        CurrentTarget = target;
        hasAutoLocked = true;
        invisibleTimer = 0f;
        LockPoint = FindOrCreateLockPoint(target);

        if (activeIndicator != null)
            activeIndicator.Hide();

        var indicator = TargetIndicator.GetOrCreate();
        indicator.Show(LockPoint);
        activeIndicator = indicator;
    }

    private void ClearTarget()
    {
        CurrentTarget = null;
        LockPoint = null;
        invisibleTimer = 0f;

        if (activeIndicator != null)
        {
            activeIndicator.Hide();
            activeIndicator = null;
        }

        autoDetectTimer = 0f;
    }

    /// <summary>
    /// 查找目标的躯干锚点：在目标根下创建 "LockPoint" 子物体（根 + 锁定高度）。
    /// 故意不用 spine 骨骼——攻击动画中躯干上下大幅摆动（RootT.y 0.2~3.3），
    /// 取景/图标跟着骨骼会剧烈跳动；固定根+高度与动画解耦，取景稳定。
    /// </summary>
    private Transform FindOrCreateLockPoint(Transform target)
    {
        if (target == null) return null;

        var existing = target.Find("LockPoint");
        if (existing != null) return existing;

        var go = new GameObject("LockPoint");
        go.transform.SetParent(target, false);
        // 父级（BOSS 根）lossyScale=1.8 会放大 localPosition——用世界高度反推本地值，
        // 保证 LockPoint 的世界高度 = 目标根世界高度 + lockPointFallbackHeight
        float parentScaleY = Mathf.Max(Mathf.Abs(target.lossyScale.y), 0.0001f);
        go.transform.localPosition = new Vector3(0f, lockPointFallbackHeight / parentScaleY, 0f);
        return go.transform;
    }

    /// <summary>
    /// 任意目标的「锁定取景锚点」世界位置 = 目标根 + <see cref="lockPointFallbackHeight"/>（世界米数，
    /// 与父级 lossyScale 无关——localPosition 已按缩放折算过，世界偏移就是该高度）。
    /// 锁定中的目标等价于 <see cref="LockPoint"/>.position；<b>未锁定的目标也走同一口径</b>
    /// （3C 诊断探针的自由段参考目标、测试台推入的 BOSS）——取景/诊断一律用躯干锚点，
    /// 不许再用目标根位置（脚底），否则自由段的竖直取景量会整体偏低（S3 母本 §四 S3 第 4 条）。
    /// </summary>
    public Vector3 GetLockPointWorldPosition(Transform target)
    {
        if (target == null) return Vector3.zero;
        if (LockPoint != null && CurrentTarget == target) return LockPoint.position;

        var existing = target.Find("LockPoint");
        if (existing != null) return existing.position;

        return target.position + Vector3.up * lockPointFallbackHeight;
    }
}
