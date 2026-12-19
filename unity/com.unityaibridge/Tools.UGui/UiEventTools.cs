#nullable enable

using Newtonsoft.Json.Linq;
using UnityAiBridge.Sdk;

namespace UnityAiBridge.Tools.UGui
{
    /// <summary>Connects the elements of uGUI with code.</summary>
    public static class UiEventTools
    {
        [BridgeTool(
            "add_ui_listener",
            "Adds a permanent listener to a UnityEvent of an element, the way the Inspector of Unity does: a Button calls a method when it is clicked. "
            + "It is saved with the scene or the prefab and works in the game. The method is looked up by its name on the listener object and, when that is a game object, "
            + "on its components; it must be public, return void, and take nothing or one value. A method that takes the type of the value of the event "
            + "(float for a slider, bool for a toggle, int for a dropdown, string for an input field) gets that value, and is preferred to an overload without a value. Another method with one parameter of the type "
            + "int, float, string, bool or an Object is called with the fixed value of 'argument'. A property can be set by its name, such as text. "
            + "The same call a second time is not added: the answer has alreadyExists: true, and a note when that listener is switched off in the Inspector. Events are written as in the Inspector: onClick; "
            + "onValueChanged for a slider, toggle, dropdown and scrollbar; onEndEdit and onSubmit for an input field.",
            Category = "UI", Modes = ToolModes.Edit)]
        public static UiListenerResult AddUiListener(
            ToolContext context,
            [ToolParam("Id or path of the element, or of the component that has the event; also an object inside of a prefab file.")] string target,
            [ToolParam("The name of the event, such as onClick.")] string @event,
            [ToolParam("Id or path of the object, or of the component, that gets the call. Anything of the same scene, or an asset.")] string listener,
            [ToolParam("The name of the method, as in code.")] string method,
            [ToolParam("The fixed value for a method with one parameter: a number, a text, true or false, or the id or path of an object. Leave it out to call without a value, or with the value of the event.")]
            JToken? argument = null)
        {
            return UiListeners.Add(context, target, @event, listener, method, argument);
        }
    }
}
