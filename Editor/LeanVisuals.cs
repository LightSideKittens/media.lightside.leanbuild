using UnityEngine.UIElements;

namespace LightSide.Lean
{
    internal static class LeanVisuals
    {
        public static T Classed<T>(this T element, string className) where T : VisualElement
        {
            element.AddToClassList(className);
            return element;
        }

        public static Label Text(string text, string className) => new Label(text) { pickingMode = PickingMode.Ignore }.Classed(className);

        public static VisualElement Mark(string className) => new VisualElement { pickingMode = PickingMode.Ignore }.Classed(className);
    }
}
