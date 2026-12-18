using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// 调试选项的一行勾选控件：整行可点（悬停高亮），左边方框 + 勾，右边文案。
///
/// 为什么不用 UGUI <c>Toggle</c>：本界面是纯代码构建、无 sprite 资源，Toggle 需要配 graphic/过渡；
/// 自绘一行（底条 Image + 方框 + 勾 + 文字）与首尾界面的按钮同一套视觉，代码也更少。
/// </summary>
public class UIDebugToggle : MonoBehaviour, IPointerClickHandler, IPointerEnterHandler, IPointerExitHandler
{
    private Image rowBackground;
    private Image boxFace;
    private Image checkMark;
    private Action<bool> onChanged;
    private bool value;
    private bool hovered;

    private static readonly Color RowIdle = new Color(0f, 0f, 0f, 0.55f);
    private static readonly Color RowHover = new Color(1f, 0.82f, 0.45f, 0.16f);
    private static readonly Color BoxIdle = new Color(0.07f, 0.07f, 0.08f, 1f);
    private static readonly Color BoxOn = new Color(0.22f, 0.17f, 0.08f, 1f);

    /// <summary>当前是否勾选。</summary>
    public bool Value { get { return value; } }

    public void Bind(Image background, Image face, Image mark, bool initial, Action<bool> onChangedCallback)
    {
        rowBackground = background;
        boxFace = face;
        checkMark = mark;
        onChanged = onChangedCallback;
        SetValue(initial, false);
    }

    /// <summary>设置勾选状态。notify=true 才触发回调（用户点击触发；代码同步状态不触发）。</summary>
    public void SetValue(bool on, bool notify)
    {
        value = on;
        if (checkMark != null) checkMark.enabled = on;
        if (boxFace != null) boxFace.color = on ? BoxOn : BoxIdle;
        if (notify && onChanged != null) onChanged(value);
    }

    public void OnPointerClick(PointerEventData eventData)
    {
        SetValue(!value, true);
    }

    public void OnPointerEnter(PointerEventData eventData) { hovered = true; ApplyBackground(); }
    public void OnPointerExit(PointerEventData eventData) { hovered = false; ApplyBackground(); }

    private void ApplyBackground()
    {
        if (rowBackground != null) rowBackground.color = hovered ? RowHover : RowIdle;
    }
}
