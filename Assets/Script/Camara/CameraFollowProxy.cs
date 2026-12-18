using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// 相机跟随代理 — 实现速度感知的水平位置滞后
/// Proxy 仅在 XZ 平面滞后，Y 轴直接同步玩家高度
///
/// 【2026-10-11 3C 重构：位置与瞄准解耦】
/// Follow = 本 Proxy；LookAt = PlayerCameraAimTarget（不再是本 Proxy）。
/// 侧向偏移（offsetVec.x）不再由输入门控、也不直接推动 Proxy 位置，而是：
///   1) 由玩家【真实水平速度】沿相机右轴的分量驱动（速度=0 时偏移必然归零——
///      攻击/受击/硬直中角色不动 ⇒ 镜头不会因为按了 A/D 而偏，修复"以按键为准"）；
///   2) 通过 AimOffsetWorld 交给瞄准点承担 —— 相机本体不横移、只转注视点，
///      与终末地/魂系"相机钉在人物身上"的观感一致。
/// 前后轴（offsetVec.y）语义不变，仍直接推动 Proxy 位置（后走时相机后撤）。
/// </summary>
public class CameraFollowProxy : MonoBehaviour
{
    [Header("引用")]
    [Tooltip("玩家 Transform（自动通过 Tag 查找）")]
    [SerializeField] private Transform playerTransform;

    [Tooltip("移动输入 Action（检测玩家是否在移动）")]
    [SerializeField] private InputActionReference moveAction;

    [Header("滞后参数")]

    [Tooltip("判定玩家停止移动的输入阈值")]
    [Range(0f, 0.5f)]
    [SerializeField] private float moveDeadzone = 0.1f;

    [Tooltip("单帧位移超过此值判定为瞬移/闪避，直接吸附")]
    [SerializeField] private float teleportThreshold = 3f;

    private Vector3 lastPlayerXZ;
    private Transform cameraTransform;
    private Vector3 lastCamFwd;

    private void Start()
    {
        if (playerTransform == null)
        {
            var player = GameObject.FindGameObjectWithTag("Player");
            if (player != null)
                playerTransform = player.transform;
        }

        if (moveAction != null && moveAction.action != null)
            moveAction.action.Enable();

        if (playerTransform != null)
        {
            transform.position = playerTransform.position;
            lastPlayerXZ = Flatten(playerTransform.position);
        }

        if (cameraTransform == null && Camera.main != null)
            cameraTransform = Camera.main.transform;
        if (cameraTransform != null)
        {
            lastCamFwd = Flatten(cameraTransform.forward);
            // proxySideWorld 语义为"相对玩家的侧向偏移"，静止无偏移 → 初始化为 0
            proxySideWorld = 0f;
        }
    }

    private void Update()
    {
        UpdateProxyPosition();
    }

    // 原为 LateUpdate：与 CinemachineBrain 的 LateUpdate 同阶段，执行顺序不确定——
    // Brain 若先执行，相机永远取上一帧的 Proxy 位置=高频抖动（锁定取景修正叠加后更明显）。
    // 挪到 Update：每帧时序固定为 Update(Proxy 移动) → LateUpdate(Brain 读最新位置)。
    private void UpdateProxyPosition()
    {
        if (playerTransform == null) return;

        // 玩家位置（Proxy 与 Brain 都读同一位置；振荡根因已定位为
        // CinemachineCollider 把玩家当障碍物瞬移相机，非 root motion 时序）
        Vector3 currentPlayerXZ = Flatten(playerTransform.position);

        // 瞬移/闪避检测
        float frameMove = Vector3.Distance(currentPlayerXZ, lastPlayerXZ);
        if (frameMove > teleportThreshold)
        {
            smoothedBaseXZ = new Vector2(currentPlayerXZ.x, currentPlayerXZ.z); // 真实瞬移：平滑基准同步归位，别让它慢慢追
            SnapToPlayer();
            lastPlayerXZ = currentPlayerXZ;
            return;
        }

        bool isMoving = IsPlayerMoving();

        // 玩家帧位移（低通平滑：消除地面碰撞/鼠标残余的高频分量，这是之前向后走抖动的根源之一）
        Vector3 rawDelta = currentPlayerXZ - Flatten(new Vector3(lastPlayerXZ.x, 0, lastPlayerXZ.z));
        float deltaAlpha = 1f - Mathf.Exp(-deltaSmooth * Time.deltaTime);
        // ★ 2026-10-12 修复「侧移时玩家左移→回正→左移」循环：rawDelta 的 y 分量恒为 0
        //   （位置在上一行已被 Flatten 到 XZ 平面），旧代码把 rawDelta.y 当 Z 用
        //   ⇒ playerDelta.z 恒 0 ⇒ 玩家朝世界 Z 方向移动时"测得的侧向速度"归零
        //   ⇒ aimSideOffset 塌掉、玩家回正，朝 X 方向移动时又恢复 ⇒ 绕圈时每 180° 循环一次。
        smoothedDelta = Vector2.Lerp(smoothedDelta, new Vector2(rawDelta.x, rawDelta.z), deltaAlpha);
        Vector3 playerDelta = new Vector3(smoothedDelta.x, 0, smoothedDelta.y);

        if (cameraTransform == null)
        {
            if (Camera.main != null) cameraTransform = Camera.main.transform;
            else return;
        }

        // ===== 分轴传导模型 v5（2026-10-11：位置 / 瞄准解耦） =====
        // 前后轴（Y）—— 仍由 Proxy 位置承担：
        //   - 后走：偏移增长（玩家在相机前，远离屏幕中心）到 offsetHoldMax
        //   - 前冲：偏移快速收缩到 0 → Proxy=player → 相机紧贴玩家 → 玩家比例不变
        //   - 停止：recenterSpeed 缓慢回正
        // 侧向轴 —— 改由【瞄准点】承担（不再推动 Proxy 位置）：
        //   - 判定量 = 玩家真实侧向速度（见下方"侧向偏移：速度驱动"段），不是按键输入；
        //   - 由 PlayerCameraAimTarget 施加到 LookAt，相机本体不横移（只转注视点）；
        //   - sideOffsetOnProxy=true 可切回"侧移走 Proxy 位置"的旧模型做 A/B 对比。
        //
        // 相机朝向变化时（取景修正/手动转视角），offsetVec.y 跟随旋转——
        // 保持"相对相机"的语义，否则相机一转偏移方向突变 = Proxy 跳变。
        // 侧向偏移方向由 AimOffsetWorld 每帧现算（cameraRight × aimSideOffset），天然随动。
        Vector3 camRight = Flatten(cameraTransform.right).normalized;
        Vector3 camBack = Flatten(-cameraTransform.forward).normalized;
        currentCamRight = camRight; // 供 AimOffsetWorld 使用（相机朝向变化时偏移方向随动）

        // 偏移向量跟随相机旋转（XZ 平面增量旋转）
        Vector3 camFwdNow = Flatten(cameraTransform.forward);
        if (lastCamFwd.sqrMagnitude > 0.001f && camFwdNow.sqrMagnitude > 0.001f)
        {
            Quaternion rotDelta = Quaternion.FromToRotation(lastCamFwd.normalized, camFwdNow.normalized);
            Vector3 rotated = rotDelta * new Vector3(offsetVec.x, 0f, offsetVec.y);
            offsetVec = new Vector2(rotated.x, rotated.z);
        }
        lastCamFwd = camFwdNow;

        float fwdComponent = Vector3.Dot(playerDelta, -camBack);    // 前后分量（+前 -后）

        // 玩家真实水平速度（米/秒，低通后）。攻击/格挡/受击硬直期间 PlayerMove 不产生位移，
        // 这里自然读到 0 —— 侧向偏移因此归零，无需任何"锁状态"开关。
        playerPlanarSpeed = playerDelta.magnitude / Mathf.Max(Time.deltaTime, 1e-5f);

        // 前后偏移：后走增长、前冲平滑收缩（SmoothDamp：后走积累的偏移切回前进时
        // 不再以 10/s 线性猛拉清空——0.5→0 曾在 0.05s 内完成=镜头前后跳变）、停止缓慢回正
        // ★ 2026-10-12 闪避门控（用户问题 2：闪避会让相机被甩开、几秒后才回正）：
        //   闪避位移不参与偏移建模，已有偏移快速回收；跟随上限另行放宽（见下方 followCap）。
        bool dodging = IsPlayerDodging;
        // ★ 2026-10-17 修复「破防（体力耗尽被打穿格挡）后相机完全不动、人物自己向后退」：
        //   破防击退 / 招架反应的位移是【脚本或动画强加】的，不是玩家「往后走」的意图。旧逻辑按后走处理
        //   ⇒ offsetVec.y 一路建到 offsetHoldMax(0.6m)，而 Proxy = 玩家 + camBack*offset
        //   ⇒ 相机被钉在原地（玩家退 0.7m、相机只退 0.1m）＝ 观感「视角完全不动、人物向后退」。
        //   与闪避同一口径：硬控位移期间【冻结】前后偏移，让相机与玩家的强制位移 1:1 同步。
        bool forcedMove = IsPlayerForcedDisplacement;
        if (forcedMove)
        {
            // ★ 2026-10-17：破防击退 / 招架反应等【硬控强制位移】——既不建立偏移，也把已有偏移收掉，
            //   让相机在这段强制位移里追上玩家。只冻结（不回收）不够：偏移若在破防前就存在
            //   （例如刚往后走过），整段击退相机会停在原地。回收用连续位移，不做跳变。
            // ★ 2026-10-22（MCP 实测）：击退只有 0.35m、持续 1.8s，2 m/s 的软收已经跟不上，
            //   实测残留 dProxyPlayer 0.076m（≈ 玩家被多拉近 7cm）。改为上升沿直接归零 + 基础位置直钉玩家，
            //   让强制位移段内 Proxy 与玩家严格 1:1；关掉本开关即回到 2 m/s 软收。
            if (hardSnapOnForcedMove)
            {
                offsetVec = Vector2.zero;
                proxySideWorld = 0f;
                smoothedBaseXZ = new Vector2(currentPlayerXZ.x, currentPlayerXZ.z);
            }
            else
            {
                offsetVec.y = Mathf.MoveTowards(offsetVec.y, 0f, forcedOffsetRecoverSpeed * Time.deltaTime);
            }
        }
        else if (dodging)
        {
            // ★ 2026-10-12 修正：闪避期间【冻结】前后偏移——既不建立也不回收。
            //   上一版这里是"快速回收"，实测造成两个可见 BUG（用户报）：
            //     ① 锁定时侧向闪避：偏移被清零 ⇒ 玩家屏位瞬间回中心 ⇒ 构图镜像把偏置从 −20.6° 甩到 +8.1°
            //        ⇒ 相机 0.5s 内转 64°（峰值 272°/s）=「幅度巨大的惯性抖动」；
            //     ② 未锁定时侧前方走→闪避：玩家先回屏幕中心、闪避结束再跳回原边界位置（≈0.5s）。
            //   冻结后"闪避完全不影响构图"，而位移仍由下面的跟随（dodgeFollowSpeed）负责。
        }
        else if (fwdComponent < 0f) // 向相机方向移动（后走）
            offsetVec.y = Mathf.Min(offsetVec.y - fwdComponent, offsetHoldMax);
        else if (isMoving) // 前冲/前进：平滑收缩到 0（Proxy=player 紧贴，比例不变）
            offsetVec.y = Mathf.SmoothDamp(offsetVec.y, 0f, ref offsetYVel, offsetYSmoothTime, Mathf.Infinity, Time.deltaTime);
        else // 停止：缓慢回正
            offsetVec.y = Mathf.MoveTowards(offsetVec.y, 0f, recenterSpeed * Time.deltaTime);

        // ===== 侧向偏移：速度驱动（2026-10-11 重构，取代输入门控） =====
        // 旧实现的判定量是 moveInput.x（按键输入）。攻击/格挡/受击硬直期间 PlayerMove.CanMove=false，
        // 角色一毫米不动，但输入向量照样读到 A/D ⇒ 镜头照样偏（"以按键为准而非以人物为准"）。
        // 现在判定量是玩家【真实水平速度】（由 playerDelta 导出，root motion 位移也计入）：
        //   角色没动 ⇒ 速度 0 ⇒ 偏移必然指数归零，不需要任何额外锁状态。
        // 近似的可逆一阶积分：
        //   d(offset)/dt = (target(speed) - offset) / tau
        //   其中 target = -lateralSpeed / maxStrafeSpeed * maxSideOffset
        // 展开后即"按实际侧向速度成比例积累、松手按同一时间常数回收"，
        // 且满速侧移的偏移期望值恰为 maxSideOffset（与旧行为的上限口径一致）。
        // 方向：玩家向相机右方移动（lateralSpeed>0）→ 注视点向左偏 → 玩家显示在屏幕右侧（肩后视角）。
        float lateralSpeed = Vector3.Dot(playerDelta / Mathf.Max(Time.deltaTime, 1e-5f), camRight);
        if (Mathf.Abs(lateralSpeed) < lateralSpeedDeadzone) lateralSpeed = 0f;
        // 闪避不建立侧向偏移（否则侧闪会把注视点瞬间甩到一边）；
        // ★ 2026-10-14 起【攻击/卡肉期同样冻结】：攻击吸附突进的水平分量是脚本位移、不是玩家侧移意图。
        //   实测它会驱动 aimSideOffset ⇒ 玩家屏内横向滑动（空挥晃动残量：X 极差 0.0115）。与闪避同一口径。
        bool freezeLateral = dodging || forcedMove || IsPlayerAttacking;
        if (freezeLateral) lateralSpeed = 0f;

        float strafeSpeed = Mathf.Max(maxStrafeSpeed, 0.01f);
        // ★ 2026-10-12：补上限钳制。原式对 lateralSpeed > maxStrafeSpeed 线性外推（侧闪 13.6 m/s ⇒ 目标 2.7m，
        //   实测偏移冲到 1.34，是文档承诺上限(0.6)的两倍多）⇒ 玩家被推到 −0.33 NDC 且长期不收敛。
        float aimTarget = Mathf.Clamp(-lateralSpeed / strafeSpeed * maxSideOffset, -maxSideOffset, maxSideOffset);
        float aimTau = Mathf.Abs(lateralSpeed) > 0f ? aimOffsetTau : aimRecenterTau;
        float aimAlpha = 1f - Mathf.Exp(-Time.deltaTime / Mathf.Max(aimTau, 0.001f));
        if (!freezeLateral)
            aimSideOffset = Mathf.Lerp(aimSideOffset, aimTarget, aimAlpha);   // 闪避/攻击期间冻结（见上）

        // 【已删除】输入门控侧移建立/两段式回正逻辑（sideInput / sideSwitchGrace /
        // sideFwdTransitionWindow / recenterFastSpeed / sideSmoothVel / sideInputPrev /
        // sideRecenterBase 等）。判定量从"按键输入"改为"真实速度"后，这些分支及其全部调参
        // 都不再需要。这些 [SerializeField] 字段保留仅为兼容场景序列化数据，不再被读取。

        // ===== Proxy 位置 =====
        // 侧向分量：
        //   sideOffsetOnProxy = true  → 侧移由 Proxy 位置承担（旧模型，用于 A/B 对比实验）；
        //   sideOffsetOnProxy = false → 侧向分量恒为 0：侧移完全由 PlayerCameraAimTarget 承担，
        //     Proxy 只跟玩家（相机本体不横移）。速度驱动的 aimSideOffset 自带时间常数，
        //     不再叠加 proxySideWorld 的第二层阻尼——旧实现"偏移先 0.12s 建立、Proxy 再 0.5s 追上"
        //     的两级指数串联正是"侧移轨迹和模板不一样"的根源。
        float targetSideRel = sideOffsetOnProxy ? -aimSideOffset : 0f;
        float sideAlpha = 1f - Mathf.Exp(-sideProxySmooth * Time.deltaTime);
        proxySideWorld = Mathf.Lerp(proxySideWorld, targetSideRel, sideAlpha);

        // ★ 2026-10-13 攻击跟随松弛（问题① C1-C4）：attackLocked 上移（原 followCap 处表达式，语义不变），
        //   τ 与钳制共用同一条 attackRamp 一阶缓变（进出攻击同一时间常数；硬切=解除拽拉爆发，规格 §7 反例）。
        bool attackLocked = IsPlayerAttacking || (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen);
        float rampTarget = (enableAttackFollowRelax && attackLocked) ? 1f : 0f;
        attackRamp += (rampTarget - attackRamp) * (1f - Mathf.Exp(-Time.deltaTime / Mathf.Max(followTauRampTau, 0.001f)));
        float tauEff = Mathf.Lerp(followSmoothTau, followSmoothTau * attackFollowTauScale, attackRamp);
        float clampEff = Mathf.Lerp(maxClampDist, maxClampDist * attackClampScale, attackRamp);

        // ★★ 2026-10-13 根因修复：跟随【基础位置】本身做一阶平滑（τ = followSmoothTau）。
        //    旧实现把相机直接钉在玩家原始 XZ（只有偏移做了平滑）⇒ 攻击 root motion / 闪避爆发 / 控制器修正
        //    1:1 灌进相机；事后又靠"速度上限"去削，结果变成"滞后 + 事后追赶"——两种都是晃。
        //    平滑后：位移仍是连续的（无上限、无追赶），只是把高频/瞬跳滤掉 → 这才是"不被动画拖动"的正确手段。
        {
            float baseAlpha = 1f - Mathf.Exp(-Time.deltaTime / Mathf.Max(tauEff, 0.001f));
            smoothedBaseXZ = Vector2.Lerp(smoothedBaseXZ, new Vector2(currentPlayerXZ.x, currentPlayerXZ.z), baseAlpha);
        }
        Vector3 newProxyXZ = new Vector3(smoothedBaseXZ.x, 0f, smoothedBaseXZ.y) + camRight * proxySideWorld + camBack * offsetVec.y;

        // 全方向钳制：Proxy 与玩家的水平距离永不超过 maxClampDist
        Vector3 finalOffset = newProxyXZ - currentPlayerXZ;
        if (finalOffset.magnitude > clampEff)
            newProxyXZ = currentPlayerXZ + finalOffset.normalized * clampEff;

        // ★ 2026-10-12 跟随限速：抑制攻击/冲刺 root motion 的单帧瞬跳传导成镜头晃动。
        //   实测：空挥攻击时玩家 transform 会出现单帧 0.33m（≈87 m/s）的瞬跳（正常冲刺只有 0.02m/帧），
        //   而 Proxy 是"直接钉到玩家位置"没有位置平滑 ⇒ 相机被硬拽 0.33m ⇒ 用户看到的"轻微晃动"。
        //   按【速度】限幅（与帧率无关）：正常跑 3 / 冲刺 6 m/s 完全不受影响；瞬跳被削平。
        //   注意：只限制"跟随"，不改变偏移/钳制语义；真实的瞬移由上面的 teleportThreshold 分支吸附。
        // ★ 2026-10-22：强制位移（破防击退/招架反应）期间不限速——Proxy 已直钉玩家，限速反而制造滞后。
        if (!forcedMove)
        {
            Vector3 curXZ = Flatten(transform.position);
            Vector3 stepVec = new Vector3(newProxyXZ.x, 0f, newProxyXZ.z) - curXZ;
            // ★ 2026-10-12 自适应跟随上限（取代"闪避特例放行到 25m/s"）：
            //   上限 = max(基础上限, 玩家【低通后】水平速度 × 1.2)。
            //   为什么这样分：闪避是"平滑加速到 ~14 m/s 并持续 ~0.3s"的位移 ⇒ 低通速度真的到 14 ⇒ 上限抬到 17 ⇒ 跟得上；
            //   而攻击 root motion 是 1~2 帧的位置不连续（瞬时 40~350 m/s，但低通速度只有几 m/s）⇒ 基础上限生效、被削平。
            //   旧写法（闪避期间一律放行到 25m/s）会把攻击瞬跳也放进来 = 用户报的"闪避+空挥时相机轻微晃动"。
            //   攻击/卡肉期间【不抬升】：攻击 root motion 的位移是"动画带着走"，不该让镜头跟着抖
            //   （用户报的"闪避+空挥攻击时相机轻微晃动"）；只按基础上限跟，事后正常追上。
            //   【2026-10-13 更新】攻击期防晃改由上方 τ/钳制缓变承担（attackFollowTauScale/attackClampScale/followTauRampTau/attackRamp），
            //   attackFollowSpeed=30 现为纯安全网；历史「压到 2.5」的滞后+事后追赶=已废弃设计（失败史：更晃）。
            float followCap = attackLocked ? Mathf.Max(0.5f, attackFollowSpeed) : Mathf.Max(maxFollowSpeed, playerPlanarSpeed * 1.2f);
            float maxStep = Mathf.Max(0.001f, followCap) * Mathf.Max(Time.deltaTime, 1e-5f);
            if (stepVec.magnitude > maxStep)
                newProxyXZ = curXZ + stepVec.normalized * maxStep;
        }

        float newY = SmoothProxyY(playerTransform.position.y);
        transform.position = new Vector3(newProxyXZ.x, newY, newProxyXZ.z);

        lastPlayerXZ = currentPlayerXZ;
    }

    [Header("3C 重构：位置/瞄准解耦")]
    [Tooltip("侧向偏移是否仍推动 Proxy 位置。关闭（默认）时侧向偏移只作用于瞄准点——相机本体不横移，玩家在屏幕上偏移、观察方向随之转动（终末地/魂系观感）")]
    [SerializeField] private bool sideOffsetOnProxy = false;
    [Tooltip("速度→侧向偏移 的响应时间常数（秒）：越小偏移跟随速度越快。0.15s ≈ 3m/s 满速侧移时偏移达上限")]
    [SerializeField] private float aimOffsetTau = 0.15f;
    [Tooltip("侧向偏移回正时间常数（秒）：角色实际停止后瞄准点回正中线。比建立略快，避免停止后镜头还在慢慢摆")]
    [SerializeField] private float aimRecenterTau = 0.12f;
    [Tooltip("侧向速度死区（米/秒）：低于此值不产生偏移，滤掉角色微小修正/动画位移残留")]
    [SerializeField] private float lateralSpeedDeadzone = 0.15f;
    [Tooltip("满偏移参考速度（米/秒）：玩家侧向速度达到此值时瞄准点偏移达 maxSideOffset。应与 PlayerMove.runSpeed 同口径（3），冲刺时会自然超过上限被钳住")]
    [SerializeField] private float maxStrafeSpeed = 3f;

    [Header("分轴传导模型")]
    [Tooltip("全方向钳制距离（米）：Proxy 与玩家水平距离的上限")]
    [SerializeField] private float maxClampDist = 0.8f;

    [Tooltip("【跟随限速】Proxy 跟随玩家的最大速度（米/秒）：玩家单帧位移超过 该值×dt 时，Proxy 按该速度跟。\n" +
             "2026-10-12 新增：攻击/冲刺时玩家 transform 会出现单帧 0.33m（≈87 m/s）的 root motion 瞬跳，\n" +
             "Proxy 原本直接钉到玩家位置 ⇒ 相机被硬拽一下（用户报的「冲刺空挥时轻微晃动」）。\n" +
             "奔跑 3 / 冲刺 6 ⇒ 15 对正常移动零影响；瞬移仍由 teleportThreshold 分支吸附。")]
    [SerializeField] private float maxFollowSpeed = 30f;

    [Tooltip("【跟随平滑时间常数】（秒）：Proxy 基础位置对玩家 XZ 的一阶平滑。0 = 关闭平滑 = 逐帧 1:1 钉住玩家（3C大改前的行为）。\n" +
             "⚠ 2026-10-13 实测结论：任何非零 τ 都会让「玩家屏内相对位置」在攻击/闪避位移期间变化 = 用户看到的晃动。\n" +
             "空挥攻击实测（玩家前移1.43m）：τ=0.03 ⇒ 屏内Y极差 0.0236 / Proxy滞后 0.634m；τ=0 ⇒ 屏内Y极差 0.0016 / 滞后 0.041m。\n" +
             "注意「相机绝对 jerk」反而变大（350 vs 40 m/s²）——但相机与玩家同步移动，玩家屏内几乎不动 ⇒ 观感稳定。\n" +
             "改大此值会让镜头更「飘」但人物在屏内滑动，勿再调大。")]
    [SerializeField] private float followSmoothTau = 0f;

    [Tooltip("攻击/卡肉期间跟随 τ 放大倍数。⚠ 已退役为 1：τ=0 后本项无意义；历史上取 8 会让攻击期滞后暴增（实测 Proxy 滞后 0.961m、玩家屏内滑动），正是用户报的「空挥晃动」根因之一")]
    [SerializeField] private float attackFollowTauScale = 1f;

    [Tooltip("攻击/卡肉期间 maxClampDist 放大倍数。⚠ 已退役为 1：τ=0 后无滞后，不需要放宽钳制（放宽反而允许相机远离玩家）")]
    [SerializeField] private float attackClampScale = 1f;

    [Tooltip("attackRamp 一阶缓变时间常数（秒），进出攻击共用。禁止设 0：0=硬切=解除瞬间滞后 2.4m 撞回 0.8m 钳制=拽拉爆发（模型反例见 §7/§13）")]
    [SerializeField] private float followTauRampTau = 0.35f;

    [Tooltip("攻击期跟随松弛总开关。⚠ 已关闭(false)：2026-10-13 实测该松弛会让玩家在攻击位移期间屏内滑动（空挥晃动）。开启=回滚到 3c大改6 的攻击期松弛行为（复测 A/B 用）")]
    [SerializeField] private bool enableAttackFollowRelax = false;

    [Tooltip("【攻击期间跟随上限】攻击/卡肉时 Proxy 的跟随速度（米/秒）。现值 30 = 纯安全网。\n" +
             "攻击期防晃由 τ/钳制缓变承担（attackFollowTauScale/attackClampScale/followTauRampTau/enableAttackFollowRelax）。\n" +
             "历史「压到 2.5」的滞后+事后追赶为已废弃设计（失败史：更晃），勿复归。")]
    [SerializeField] private float attackFollowSpeed = 30f;

    /// <summary>攻击/卡肉期间的跟随上限（供注视点同口径使用）。</summary>
    public float AttackFollowSpeed => attackFollowSpeed;

    // 注（2026-10-12）：原 dodgeFollowSpeed（闪避期间放行到 25m/s）已删除——
    //   它让攻击 root motion 的单帧瞬跳也能通过（用户报"闪避+空挥时相机轻微晃动"）。
    //   现在改为按【低通后的玩家水平速度】自适应抬高上限（见 UpdateProxyPosition 内 followCap）。

    // 注（2026-10-12）：原 dodgeOffsetReleaseSpeed（闪避期间回收偏移）已删除——
    //   实测"回收"会让玩家先回屏幕中心再跳回原位（未锁定）、并让锁定态构图镜像大幅甩动。
    //   现在闪避期间偏移一律【冻结】，不需要回收速度参数。
    [Tooltip("玩家帧位移低通系数（越大越紧跟原始移动，越小越平滑。8=充分消除向后走残余高频）")]
    [SerializeField] private float deltaSmooth = 12f;
    [Tooltip("停止移动后镜头缓慢回正的速度（越大回正越快）")]
    [SerializeField] private float recenterSpeed = 0.5f;

    private Vector2 smoothedDelta; // 平滑后的玩家帧位移

    // 兼容旧接口（IsProxyMoving 供取景修正暂停判定）

    [Header("统一偏移模型")]
    [Tooltip("硬控强制位移（破防击退 / 招架反应）期间【已有】前后偏移的回收速度（米/秒）：0 = 只冻结不回收。\n" +
             "为什么需要：偏移若在破防前就已存在（例如刚往后走过），只冻结会让相机整段停在原地、人物自己后退；\n" +
             "1~3 m/s 可在击退段（约 1.8s）内把相机连续拉回玩家，不产生跳变。\n" +
             "调大 = 相机更快贴回玩家；调小 = 更接近旧观感（相机不动）。\n" +
             "【在哪里配置】场景物体 CameraFollowProxy 上的本组件")]
    [SerializeField] private float forcedOffsetRecoverSpeed = 2f;

    [Tooltip("强制位移（破防击退 / 招架反应）的上升沿直接把残留前后偏移归零、基础位置直钉玩家（默认开）。\n" +
             "为什么需要：击退只有 0.35m、持续 1.8s，2 m/s 的软收追不上，实测残留 dProxyPlayer 0.076m\n" +
             "（＝玩家被多拉近 7cm）。开启后强制位移段内 Proxy 与玩家严格 1:1。\n" +
             "关掉 = 回到只按 forcedOffsetRecoverSpeed 软收（旧行为，A/B 对比用）。\n" +
             "【在哪里配置】场景物体 CameraFollowProxy 上的本组件")]
    [SerializeField] private bool hardSnapOnForcedMove = true;

    [Tooltip("后退偏移上限（米）：向后跑时人物偏离屏幕中心的最大距离")]
    [SerializeField] private float offsetHoldMax = 0.6f;
    [Tooltip("（已弃用）前进偏移收缩速度：已被 offsetYSmoothTime 的 SmoothDamp 收敛取代，保留仅为兼容")]
    [SerializeField] private float offsetShrinkSpeedMoving = 10f;
    [Tooltip("侧向偏移上限（米）：侧移时人物偏离屏幕中心的最大距离")]
    [SerializeField] private float maxSideOffset = 0.6f;
    [Tooltip("侧移平滑时间（秒）：SmoothDamp 半程时间——按下 A/D 建立偏移、A/D 交替换向共用（速度跨帧连续，交替必经中间不跳变）")]
    [SerializeField] private float sideSmoothTime = 0.12f;
    [Tooltip("换向宽限（秒）：松开 A/D 后此时间内再次按下（A/D 交替的输入间隙帧），偏移保持不回正，等待反向续接")]
    [SerializeField] private float sideSwitchGrace = 0.1f;
    [Tooltip("停止侧移后回正时长（秒）：easeOut 先快后慢回到中心（无两段速度突变）")]
    [SerializeField] private float recenterTime = 0.6f;
    [Tooltip("侧向偏移单帧最大变化（米/标准帧）：硬上限钳制，任何分支都不产生瞬间跳变（按帧率归一）")]
    [SerializeField] private float maxSideDeltaPerFrame = 0.03f;
    [Tooltip("侧向 Proxy 慢速平滑系数：仅在 sideOffsetOnProxy=true（旧模型对比）时生效——Proxy 位置慢追侧向偏移")]
    [SerializeField] private float sideProxySmooth = 30f;
    [Tooltip("侧移→前/后衔接窗口（秒）：松开侧移后此时间内按了前/后键，回正全程用慢速（左→左前→前顺滑过渡，不快速拉回镜头）")]
    [SerializeField] private float sideFwdTransitionWindow = 0.2f;
    [Tooltip("回正快段速度（米/秒）：保留字段（旧两段式已弃用，仅作参考）")]
    [SerializeField] private float recenterFastSpeed = 2f;

    private Vector2 offsetVec; // 当前偏移（X=侧向，Y=前后，相对相机朝向）

    // 前进收缩 SmoothDamp 状态（后走积累的 Y 偏移切回前进时平滑收敛，防跳变）
    private float offsetYVel;
    [Tooltip("前进收缩平滑时间（秒）：后走偏移切回前进时的 SmoothDamp 半程时间")]
    [SerializeField] private float offsetYSmoothTime = 0.12f;

    // 侧向 SmoothDamp 速度状态（跨帧连续——A/D 交替换向时自动反向平滑，无重启）
    private float sideSmoothVel;
    // 上一帧是否按下侧移（A/D）——回正基准记录用
    private bool sideInputPrev;
    // 最近一次松开侧移的时间（换向宽限/侧移→前/后衔接判定用）
    private float sideInputOffTime = -999f;
    // 两段式回正：停止侧移时的偏移基准（基点 = 基准 × 65%）
    private float sideRecenterBase;
    // 最近一次松开侧移的时间（侧移→前/后衔接判定用）
    private float sideReleaseTime = -999f;
    // Proxy 相对玩家的侧向偏移（沿 camRight 轴）：慢速平滑追 offsetVec.x。
    // 语义为"相对"而非"绝对投影"——相机旋转不改变此量，消除静止转视角抖动。
    private float proxySideWorld;

    [Header("Y 平滑")]
    [Tooltip("Proxy Y 平滑系数（越大越紧跟玩家高度）。平滑吸收 root motion 的 Y 沉降/回弹（闪避起身下蹲等），消除镜头垂直突变")]
    [SerializeField] private float ySmoothFactor = 15f;
    [Tooltip("玩家 Y 相对锚点偏离超过此值（米）判定为 root motion 大幅 Y 波动（闪避/冲刺下蹲起身），冻结 Proxy Y")]
    [SerializeField] private float yFreezeThreshold = 0.04f;
    [Tooltip("冻结解除后 Proxy Y 限速恢复的速度（米/秒），避免冻结结束瞬间跳变")]
    [SerializeField] private float yFreezeRecoverSpeed = 2f;
    private float smoothedProxyY;
    private bool yFrozen;
    private bool yAnchorSet;
    private float yAnchor;

    /// <summary>
    /// 平滑后的 Proxy Y：硬同步玩家 Y 会把 root motion 的 Y 沉降
    /// （闪避→冲刺过渡动画 RootT.y 从 -0.055 下蹲回升到 0.55）直接传导为镜头垂直突变。
    /// 锚点偏差冻结：玩家 Y 偏离锚点（波动前基准）超过 yFreezeThreshold 时冻结 Proxy Y，
    /// 视角保持水平不向下；玩家回到锚点附近后以 yFreezeRecoverSpeed 限速恢复（不跳变）。
    /// 测量波动本身而非动画状态/速度窗口——覆盖闪避+冲刺全周期，无窗口空洞。
    /// </summary>
    private float SmoothProxyY(float playerY)
    {
        if (smoothedProxyY == 0f && playerY != 0f)
        {
            smoothedProxyY = playerY; // 首次初始化
            yAnchor = playerY;
            yAnchorSet = true;
            return playerY;
        }

        if (!yFrozen)
        {
            // 玩家偏离锚点超过阈值 → root motion 大幅波动（闪避/冲刺下蹲）→ 冻结
            if (yAnchorSet && Mathf.Abs(playerY - yAnchor) > yFreezeThreshold)
            {
                yFrozen = true;
                return smoothedProxyY;
            }

            // 正常跟随：锚点跟随玩家（长期高度变化如上下坡仍能跟上）
            if (yAnchorSet)
                yAnchor = Mathf.Lerp(yAnchor, playerY, 1f - Mathf.Exp(-1.5f * Time.deltaTime));

            float a = 1f - Mathf.Exp(-ySmoothFactor * Time.deltaTime);
            smoothedProxyY = Mathf.Lerp(smoothedProxyY, playerY, a);
            return smoothedProxyY;
        }

        // 冻结期间：玩家回到锚点附近（波动前基准站高）→ 解除冻结
        // （此时 smoothedProxyY 与 playerY 接近，后续 Lerp 无猛拉）
        if (yAnchorSet && Mathf.Abs(playerY - yAnchor) < yFreezeThreshold * 0.5f)
        {
            yFrozen = false;
            smoothedProxyY = playerY; // 锚点=当前位置，无缝交接正常跟随
            return smoothedProxyY;
        }

        // 玩家仍偏离（起身过程中）：限速微调（防止长时间冻结后高度差过大）
        smoothedProxyY = Mathf.MoveTowards(smoothedProxyY, playerY, yFreezeRecoverSpeed * Time.deltaTime);
        return smoothedProxyY;
    }

    /// <summary>
    /// 吸附到玩家（瞬移/闪避/重生/交还时调用），清除滞后与残留偏移。
    /// 侧向瞄准偏移必须一起清零：瞬移后若保留旧偏移，瞄准点会挂在玩家侧方一段时间
    /// （一阶低通要 0.36s 才收干净），表现为"刚落地镜头歪着"。
    /// </summary>
    public void SnapToPlayer()
    {
        if (playerTransform == null) return;
        transform.position = playerTransform.position;
        smoothedBaseXZ = new Vector2(playerTransform.position.x, playerTransform.position.z);
        proxySideWorld = 0f;
        offsetVec = Vector2.zero;
        aimSideOffset = 0f;
        playerPlanarSpeed = 0f;
        smoothedDelta = Vector2.zero;
        smoothedProxyY = playerTransform.position.y;
        yFrozen = false;
        yAnchor = playerTransform.position.y;
        yAnchorSet = true;
    }

    /// <summary>
    /// 瞄准点相对玩家的世界偏移（当前只有侧向分量）。
    /// PlayerCameraAimTarget 每帧读取：aimPos = 玩家 + CameraRight * AimSideOffset。
    /// 语义：「相机注视点相对玩家身躯的偏移」，正值 = 注视点在玩家右侧。
    /// </summary>
    public Vector3 AimOffsetWorld =>
        currentCamRight * aimSideOffset;

    /// <summary>瞄准侧向偏移标量（米，沿相机右轴）。正值 = 注视点在玩家右侧。</summary>
    public float AimSideOffset => aimSideOffset;

    /// <summary>玩家真实水平速度（米/秒，低通后）。攻击/硬直/停手时为 0。</summary>
    public float PlayerPlanarSpeed => playerPlanarSpeed;

    /// <summary>
    /// Proxy 的平滑世界 Y。瞄准点的基线高度必须用它而不是玩家原始 Y——
    /// SmoothProxyY 专为吸收 root motion 的下蹲/起身（闪避·冲刺）Y 突变而存在，
    /// 若注视点直接吃玩家原始 Y，那部分抖动会绕开平滑从垂直方向漏回镜头。
    /// </summary>
    public float SmoothedY => transform.position.y;

    private Vector2 smoothedBaseXZ;   // 基础位置的平滑值（相机/注视点共用的跟随基准）
    private float attackRamp;         // 攻击跟随松弛缓变状态（0=平时 / 1=攻击·卡肉），进出共用 followTauRampTau

    /// <summary>
    /// 平滑后的跟随基准位置（XZ，Y=0）。注视点必须吃同一个值——否则相机位置平滑了、注视点还是吃玩家原始
    /// 位置，视线照样被 root motion 拽（这正是"位置平滑了但还在晃"的原因）。
    /// </summary>
    public Vector3 SmoothedBaseXZ => new Vector3(smoothedBaseXZ.x, 0f, smoothedBaseXZ.y);

    private Vector3 currentCamRight = Vector3.right;
    private float aimSideOffset;
    private float playerPlanarSpeed;

    private PlayerDodge playerDodge;
    private bool playerDodgeResolved;

    /// <summary>
    /// 玩家是否正在闪避。闪避是【主动】的爆速位移（实测 13.6 m/s），语义上与"受击/攻击的 root motion 瞬跳"不同：
    /// 前者必须让镜头跟上、且不参与偏移建模（用户预期：闪避不影响构图）；后者必须被限速削掉。
    /// 懒解析：PlayerDodge 由玩家物体提供，Proxy 的 Start 顺序不定。
    /// </summary>
    private PlayerAttack playerAttack;
    private bool playerAttackResolved;

    /// <summary>玩家是否正在攻击（含卡肉）。攻击期间不允许"按实际速度抬高跟随上限"——见 followCap。</summary>
    public bool IsPlayerAttacking
    {
        get
        {
            if (!playerAttackResolved)
            {
                playerAttackResolved = true;
                if (playerTransform != null) playerAttack = playerTransform.GetComponent<PlayerAttack>();
            }
            return playerAttack != null && playerAttack.IsAttacking;
        }
    }

    public bool IsPlayerDodging
    {
        get
        {
            if (!playerDodgeResolved)
            {
                playerDodgeResolved = true;
                if (playerTransform != null) playerDodge = playerTransform.GetComponent<PlayerDodge>();
            }
            return playerDodge != null && playerDodge.IsDodging;
        }
    }

    private PlayerGuardController playerGuard;
    private bool playerGuardResolved;

    /// <summary>
    /// 玩家是否处于「硬控强制位移」状态（破防击退 / 招架·格挡反应）。
    /// 这类位移是脚本击退或动画强加的，不是玩家的移动意图 ⇒ 不参与偏移建模。
    /// 反例（用户 2026-10-17 报）：破防击退被当成「后走」⇒ offsetVec.y 建到 0.6m ⇒ 相机停在原地、
    /// 人物自己往后退 ⇒ 观感「相机完全不动、玩家跑出去」。
    /// 懒解析：PlayerGuardController 在玩家物体上，Proxy 的 Start 顺序不定。
    /// </summary>
    public bool IsPlayerForcedDisplacement
    {
        get
        {
            if (!playerGuardResolved)
            {
                playerGuardResolved = true;
                if (playerTransform != null) playerGuard = playerTransform.GetComponent<PlayerGuardController>();
            }
            return playerGuard != null && playerGuard.IsHardControlLocked;
        }
    }

    /// <summary>
    /// Proxy 是否正在水平追赶玩家（滞后未收敛）——取景修正等系统以此暂停，避免双反馈抖动。
    /// </summary>
    public bool IsProxyMoving
    {
        get
        {
            if (playerTransform == null) return false;
            Vector3 proxyXZ = Flatten(transform.position);
            Vector3 playerXZ = Flatten(playerTransform.position);
            return Vector3.Distance(proxyXZ, playerXZ) > 0.05f;
        }
    }

    private bool IsPlayerMoving()
    {
        if (moveAction == null || moveAction.action == null) return false;
        Vector2 input = moveAction.action.ReadValue<Vector2>();
        return input.magnitude > moveDeadzone;
    }

    /// <summary>
    /// 玩家是否正在朝相机方向移动（世界位移方向与相机 forward 点积 < -0.3）。
    /// 用实际世界位移（playerDelta）而非输入方向判定——混合输入时输入方向波动，
    /// 世界位移才是玩家真实的移动趋势。
    /// </summary>
    private bool IsPlayerMovingTowardCamera(Vector3 playerDelta)
    {
        if (playerDelta.sqrMagnitude < 0.0001f) return false;
        if (cameraTransform == null) return false;
        Vector3 camFwd = Flatten(cameraTransform.forward).normalized;
        Vector3 moveDir = playerDelta.normalized;
        return Vector3.Dot(moveDir, camFwd) < -0.3f;
    }

    private Vector3 GetMoveDirectionXZ()
    {
        if (cameraTransform == null) return Vector3.zero;
        Vector3 fwd = Flatten(cameraTransform.forward).normalized;
        Vector3 right = Flatten(cameraTransform.right).normalized;
        Vector2 input = moveAction != null && moveAction.action != null
            ? moveAction.action.ReadValue<Vector2>()
            : Vector2.zero;
        return (fwd * input.y + right * input.x).normalized;
    }

    private static Vector3 Flatten(Vector3 v) => new Vector3(v.x, 0f, v.z);
}
