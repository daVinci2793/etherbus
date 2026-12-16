using System.Linq.Expressions;
using EtherBus.Core;

namespace EtherBus.Service.Gamepads;

internal static class HidMaestroStateWriter
{
    internal static Action<GamepadInputState> Create(object controller, Type stateType, Type axisType, Type buttonType, Type hatType)
    {
        var input = Expression.Parameter(typeof(GamepadInputState), "input");
        var state = Expression.Variable(stateType, "state");
        var axesType = typeof(Dictionary<,>).MakeGenericType(axisType, typeof(float));
        var add = axesType.GetMethod("Add")!;
        var axisValues = new (string Name, Func<GamepadInputState, float> Value)[]
        {
            ("X", s => GamepadStateMapping.NormalizeStick(s.LeftStickX, false)),
            ("Y", s => GamepadStateMapping.NormalizeStick(s.LeftStickY, true)),
            ("Rx", s => GamepadStateMapping.NormalizeStick(s.RightStickX, false)),
            ("Ry", s => GamepadStateMapping.NormalizeStick(s.RightStickY, true)),
            ("Z", s => s.LeftTrigger / 255f),
            ("Rz", s => s.RightTrigger / 255f)
        };
        var axes = Expression.ListInit(Expression.New(axesType), axisValues.Select(axis =>
            Expression.ElementInit(add, Expression.Constant(Enum.Parse(axisType, axis.Name), axisType),
                Expression.Invoke(Expression.Constant(axis.Value), input))));
        var hats = Array.CreateInstance(hatType, 9);
        string[] hatNames = ["None", "North", "NorthEast", "East", "SouthEast", "South", "SouthWest", "West", "NorthWest"];
        for (int i = 0; i < hatNames.Length; i++)
        {
            hats.SetValue(Enum.Parse(hatType, hatNames[i]), i);
        }

        var buttons = Expression.Property(input, nameof(GamepadInputState.Buttons));
        var mappedButtons = Expression.Call(typeof(GamepadStateMapping), nameof(GamepadStateMapping.HidButtons), null, buttons);
        var hatIndex = Expression.Call(typeof(GamepadStateMapping), nameof(GamepadStateMapping.HatIndex), null, buttons);
        var initialize = Expression.MemberInit(Expression.New(stateType),
            Expression.Bind(stateType.GetField("Axes")!, axes),
            Expression.Bind(stateType.GetField("Buttons")!, Expression.Convert(mappedButtons, buttonType)),
            Expression.Bind(stateType.GetField("Hat")!, Expression.ArrayIndex(Expression.Constant(hats), hatIndex)));
        var submit = controller.GetType().GetMethod("SubmitState", [stateType.MakeByRefType()])
            ?? throw new InvalidOperationException("HIDMaestro controller has no compatible SubmitState method.");
        return Expression.Lambda<Action<GamepadInputState>>(
            Expression.Block([state],
                Expression.Assign(state, initialize),
                Expression.Call(Expression.Constant(controller), submit, state)), input).Compile();
    }
}
