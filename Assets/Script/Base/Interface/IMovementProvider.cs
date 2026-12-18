using UnityEngine;

public interface IMovementProvider
{
    // 移动控制（只读派生：任一硬控锁激活则不可移动/旋转；全部解锁才可）
    bool CanMove { get; }
    bool CanRotate { get; }

    // 独立硬控锁：攻击连段锁 与 受击硬直锁 分开管理。
    // 锁为或：任一锁激活 → 不能移动；恢复为与：必须所有锁都解除才可移动。
    void SetAttackLock(bool locked);
    void SetHurtLock(bool locked);
    void SetGuardLock(bool locked); // 格挡/破防锁（PlayerGuardController 第三把独立锁，勿复用攻击锁）
    
    // 输入检测
    bool IfMove();
    Vector3 GetMoveDirection();
    
    // 速度
    float GetCurrentSpeed();
    float GetSprintSpeed();
    void SetSprintState(bool sprint);
    void ResetMoveSpeed(); // 清零残留移动速度（突刺起手防 Speed 参数残留触发移动过渡）
    
    // 旋转
    float GetRotateSpeed();
    
    // 预输入攻击转向
    void EnableBuffedRotate();// 攻击开始时调用，允许本次攻击转向
    void DisableBuffedRotate();// 攻击结束时调用，禁止转向
    void CancelAttackRotate();// 攻击转向由外部接管时调用（如突刺 104f 事件瞄准）：一次性攻击转向全程不再介入
}