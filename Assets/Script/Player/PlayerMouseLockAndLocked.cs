using UnityEngine;
using UnityEngine.InputSystem;

public class PlayerMouseLockAndLocked : MonoBehaviour
{
    
    private bool mouseLocked;
    private bool pressMiddleButton;
    void Start()
    {
        // 开始界面 / 结算界面由 GameFlow 管光标：不能一进来就把鼠标锁死（否则按钮点不到）
        if (GameFlowController.GameplayInputAllowed) LockMouse();
        else ReleaseMouse();
    }

    void Update()
    {
        // 非玩法状态：Esc 交给 GameFlow（菜单里 Esc 不该切换光标锁定），这里只保证光标是放开的
        if (!GameFlowController.GameplayInputAllowed)
        {
            if (mouseLocked) ReleaseMouse();
            return;
        }
        IfRelease();
    }
    
    private void IfRelease()
    {
        if (Keyboard.current == null) return;   // 无头 / 无输入设备（批处理、部分远程会话）
        if (!Keyboard.current.escapeKey.wasPressedThisFrame) return;
        if (mouseLocked) ReleaseMouse();
        else LockMouse();
    }
    private void ReleaseMouse()
    {
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        mouseLocked = false;
    }
    
    private void LockMouse()
    {
        Cursor.visible = false;
        Cursor.lockState = CursorLockMode.Locked;
        mouseLocked = true;
    }
    
    
}