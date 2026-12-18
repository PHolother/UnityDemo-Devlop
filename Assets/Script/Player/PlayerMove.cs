using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerMove : MonoBehaviour, IMovementProvider , IDodgeProvider
{
    [Header("相机调用")]
    [SerializeField] private Transform cameraTransform;
    private Animator animator;
    private CharacterController controller;
    
    private Vector2 playerInput;
    private Vector3 moveDirection;
    private Vector3 playerMovement;

    [Header("移动速度设置")]
    private bool isSprinting;
    public float runSpeed = 3f;
    public float sprintSpeed = 6f;
    private float targetSpeed;
    private float currentSpeed;
    public float smoothSpeed = 9f;
    private int speedHash = Animator.StringToHash("Speed");
    
    [Header("转向设置")]
    public float rotateSpeed = 5f;

    [Tooltip("攻击期一次性转向的最小有效水平距离（米，默认 0.5）：锁定时「目标位置 − 玩家位置」的水平长度" +
             "小于本值时方向只剩噪声，逐帧 LookRotation 会让角色左右乱转（表现＝普攻连段前后转向）。" +
             "小于本值 ⇒ 视为转向已完成（保持当前朝向，不再尝试）")]
    [SerializeField] private float minAttackFaceDistance = 0.5f;
    
    private Vector3 bufferedRotation;
    private bool rotatedAttack;
    private TargetingSystem targetingSystem;
    private PlayerDodge playerDodge;
    private PlayerHurtController hurtCtrl;
    private Script.Base.BattleAttribute.BattleWill willRef;

    // 战意凌然加速：不再在本组件单独配「移速百分比」——统一读 BattleWill.burstSpeedMultiplier
    // （战意 ≥100% 时移速与攻速共用同一个倍率，配置位置：PlayerConfig.xlsx → PlayerBattleWill 表）。

    void Start()
    {
        animator = GetComponent<Animator>();
        controller = GetComponent<CharacterController>();
        targetingSystem = GetComponent<TargetingSystem>();
        playerDodge = GetComponent<PlayerDodge>();
        hurtCtrl = GetComponent<PlayerHurtController>();
        willRef = GetComponentInChildren<Script.Base.BattleAttribute.BattleWill>();
    }

    void Update()
    {
        if (HitstopManager.Instance != null && HitstopManager.Instance.IsFrozen) return;
        // 受击强力控制期间不接管移动/转向（第二道保险）：受击锁由 PlayerHurtController 持有到
        // **受击动画解除帧**（默认 100f/140f），正常路径 CanMove 已为 false；这里再兜一次，
        // 防任何路径提前解锁。⚠ 注意解除帧之后受击动画可能还在播（收招），但玩家已能动——所以
        // 这里读 IsStunned（控制窗口）而不是 IsHurtAnimationPlaying（动画是否在播），否则会白锁 0.3s+。
        if (hurtCtrl != null && hurtCtrl.IsStunned) return;
        UpdateAttackRotate();
        PlayerRotate();
        Move();
    }

    private Vector3 GetCameraInput()
    {
        if(cameraTransform == null) return Vector3.zero;
        
        var forward = cameraTransform.forward;
        var right = cameraTransform.right;
        forward.y = 0;
        forward.Normalize();
        right.y = 0;
        right.Normalize();
        
        var moveDirection =  forward * playerInput.y + right * playerInput.x;
        return moveDirection.normalized;
    }

    // 攻击期间的转向只执行一次
    private void UpdateAttackRotate()
    {
        if (CanRotate) return;
        if (rotatedAttack) return;

        Vector3 targetDir;

        // 锁定目标时面向敌人
        if (targetingSystem != null && targetingSystem.HasTarget)
        {
            targetDir = targetingSystem.CurrentTarget.position - transform.position;
            targetDir.y = 0;
        }
        else
        {
            if (playerInput.magnitude < 0.1f) return;
            targetDir = GetCameraInput();
        }

        if (targetDir == Vector3.zero) return;

        // 退化保护（2026-10-22）：玩家与锁定目标几乎重合时方向是噪声 ⇒ 直接放弃本次转向，
        // 否则每帧 LookRotation 都在两个相反方向之间翻，表现就是「攻击时前后转向」。
        float minFace = Mathf.Max(0f, minAttackFaceDistance);
        if (minFace > 0f && targetDir.magnitude < minFace)
        {
            rotatedAttack = true;   // 本段不再尝试（保持当前朝向）
            return;
        }

        bufferedRotation = targetDir;
        var targetRotation = Quaternion.LookRotation(bufferedRotation, Vector3.up);
    
        // 快速平滑转向（速度是正常的3-5倍）
        var fastRotateSpeed = rotateSpeed * 4f;
        transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, fastRotateSpeed * Time.deltaTime);
    
        // 接近目标角度标记完成
        if (Quaternion.Angle(transform.rotation, targetRotation) < 5f)
        {
            transform.rotation = targetRotation;
            rotatedAttack = true;
        }
    }

    // 正常移动时的转向（平滑转向）
    private void PlayerRotate()
    {
        if (!CanRotate) return;
        if (playerInput.magnitude < 0.1f) return;
        
        moveDirection = GetCameraInput();
        var targetRotation = Quaternion.LookRotation(moveDirection, Vector3.up);
        transform.rotation = Quaternion.Slerp(transform.rotation, targetRotation, rotateSpeed * Time.deltaTime);
    }

    private void Move()
    {
        if (IsDodgeActionLocked) return;
        if (!CanMove) return;
        if (isSprinting && playerInput.magnitude < 0.1f) isSprinting = false;

        // 战意凌然移速：will≥100 时直接乘 BattleWill.burstSpeedMultiplier（战意加速倍率，
        // PlayerConfig.xlsx → PlayerBattleWill 表 → burstSpeedMultiplier，1.3 = ×1.3）。
        // 与 PlayerAttack 的攻击速度共用同一个倍率字段，口径一致（取值即倍率本身）。
        float burstMove = 1f;
        if (willRef != null && willRef.CanBurst())
            burstMove = willRef.burstSpeedMultiplier;

        targetSpeed = (isSprinting ? sprintSpeed : runSpeed) * playerInput.magnitude * burstMove;
        currentSpeed = Mathf.Lerp(currentSpeed, targetSpeed, smoothSpeed * Time.deltaTime);
        animator.SetFloat(speedHash, currentSpeed);

        playerMovement = currentSpeed * moveDirection;
        controller.Move(playerMovement * Time.deltaTime);
    }

    public void GetInput(InputAction.CallbackContext ctx)
    {
        playerInput = ctx.ReadValue<Vector2>();
    }
    
    // 接口实现
    
    // 独立硬控锁：攻击连段锁 与 受击硬直锁。
    // 或语义：任一锁激活 → 不能移动/旋转（CanMove 派生 = 两锁都解除）。
    // 与语义：必须所有锁都解除才恢复移动。
    private bool attackLocked;
    private bool hurtLocked;
    private bool guardLocked;

    public void SetAttackLock(bool locked) => attackLocked = locked;
    public void SetHurtLock(bool locked) => hurtLocked = locked;
    public void SetGuardLock(bool locked) => guardLocked = locked;

    public bool CanMove => !attackLocked && !hurtLocked && !guardLocked;
    public bool CanRotate => !attackLocked && !hurtLocked && !guardLocked;
    
    public bool IfMove() => playerInput.magnitude > 0.1f;
    public Vector3 GetMoveDirection() => moveDirection;
    /// <summary>原始输入向量（格挡 BlendTree 参数分解用——GetMoveDirection 在锁定期不更新，读这个才实时）。</summary>
    public Vector2 GetRawInput() => playerInput;
    /// <summary>相机引用（格挡非锁定时 BlendTree 参数按相机系分解用）。</summary>
    public Transform CameraTransform => cameraTransform;
    
    public float GetCurrentSpeed() => currentSpeed;

    /// <summary>清零残留移动速度（大招演出解锁交还控制时用，避免按演出前的旧方向漂一段）。</summary>
    public void ResetMoveSpeed() => currentSpeed = 0f;

    /// <summary>
    /// 停掉一切移动输入（结算 / 菜单用）：PlayerInput 组件被禁用后，最后一次 ReadValue 的输入向量会
    /// 残留在 playerInput 里，角色就会**原地跑**（动画 Speed 一直是 1）。这里把输入与速度全部归零，
    /// 角色自然减速并切回待机。
    /// </summary>
    public void ClearMoveInput()
    {
        playerInput = Vector2.zero;
        moveDirection = Vector3.zero;
        playerMovement = Vector3.zero;
        isSprinting = false;
        targetSpeed = 0f;
        currentSpeed = 0f;
        if (animator != null) animator.SetFloat(speedHash, 0f);
    }
    public float GetSprintSpeed() => sprintSpeed;
    public void SetSprintState(bool sprint) => isSprinting = sprint;
    public float GetRotateSpeed() => rotateSpeed;
    
    public void EnableBuffedRotate() => rotatedAttack = false;
    public void DisableBuffedRotate() { }
    public void CancelAttackRotate() => rotatedAttack = true; // 攻击转向由外部接管（突刺事件瞄准），一次性转向全程不再介入
    
    /// <summary>IDodgeProvider：翻滚动画进行中（重力/落地判定用；125f 后仍为 true——动画还在播）。</summary>
    public bool IsDodging => playerDodge != null && playerDodge.IsDodging;

    /// <summary>行动锁（位移门槛用）：125f 后为 false ⇒ 玩家可移动，而翻滚动画仍可继续播完。</summary>
    public bool IsDodgeActionLocked => playerDodge != null && playerDodge.IsRollActionLocked;
}
