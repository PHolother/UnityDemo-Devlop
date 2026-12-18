using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

/// <summary>
/// 按钮悬停/选中反馈：直接对 Image / Text 颜色插值（Button.ColorTint 是乘算，深底上没效果）。
/// 同时响应键盘导航（选中）与鼠标（悬停）。
/// </summary>
public class UIButtonFeedback : MonoBehaviour,
    IPointerEnterHandler, IPointerExitHandler, IPointerDownHandler, IPointerUpHandler,
    ISelectHandler, IDeselectHandler
{
    private Image fill;
    private Image underline;
    private Text label;

    private Color fillIdle, fillHover;
    private Color lineIdle, lineHover;
    private Color labelIdle, labelHover;

    private bool hovered;
    private bool selected;
    private bool pressed;

    public void Bind(
        Image fillImage, Image underlineImage, Text labelText,
        Color fillIdleColor, Color fillHoverColor,
        Color lineIdleColor, Color lineHoverColor,
        Color labelIdleColor, Color labelHoverColor)
    {
        fill = fillImage;
        underline = underlineImage;
        label = labelText;
        fillIdle = fillIdleColor;
        fillHover = fillHoverColor;
        lineIdle = lineIdleColor;
        lineHover = lineHoverColor;
        labelIdle = labelIdleColor;
        labelHover = labelHoverColor;
        Apply(true);
    }

    public void OnPointerEnter(PointerEventData eventData) { hovered = true; }
    public void OnPointerExit(PointerEventData eventData) { hovered = false; pressed = false; }
    public void OnPointerDown(PointerEventData eventData) { pressed = true; }
    public void OnPointerUp(PointerEventData eventData) { pressed = false; }
    public void OnSelect(BaseEventData eventData) { selected = true; }
    public void OnDeselect(BaseEventData eventData) { selected = false; }

    private void OnDisable()
    {
        hovered = false;
        selected = false;
        pressed = false;
        Apply(true);
    }

    private void Update()
    {
        Apply(false);
    }

    /// <summary>immediate=true 直接落值（初始化/禁用时用），否则按 unscaled 时间平滑过渡。</summary>
    private void Apply(bool immediate)
    {
        bool active = hovered || selected;
        float k = immediate ? 1f : Mathf.Clamp01(Time.unscaledDeltaTime * 14f);

        Color wantFill = active ? fillHover : fillIdle;
        Color wantLine = active ? lineHover : lineIdle;
        Color wantLabel = active ? labelHover : labelIdle;
        if (pressed)
        {
            wantFill = new Color(wantFill.r, wantFill.g, wantFill.b, Mathf.Min(1f, wantFill.a + 0.12f));
            wantLabel = new Color(1f, 0.97f, 0.86f, 1f);
        }

        if (fill != null) fill.color = Color.Lerp(fill.color, wantFill, k);
        if (underline != null) underline.color = Color.Lerp(underline.color, wantLine, k);
        if (label != null) label.color = Color.Lerp(label.color, wantLabel, k);
    }
}
