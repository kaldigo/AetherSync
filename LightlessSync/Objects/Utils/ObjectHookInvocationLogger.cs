using Microsoft.Extensions.Logging;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;

namespace LightlessSync.Objects.Utils;

internal sealed class ObjectHookInvocationLogger(ILogger logger)
{
    private const string DelegateInvokeMethodName = "Invoke";

    private readonly ILogger _logger = logger;

    // keep generated delegates alive for the native hook lifetime
    private readonly List<Delegate> _wrappedDetours = [];

    public TDelegate Wrap<TDelegate>(string label, TDelegate detour)
        where TDelegate : Delegate
    {
        ArgumentNullException.ThrowIfNull(detour);

        var invoke = typeof(TDelegate).GetMethod(DelegateInvokeMethodName)
            ?? throw new ArgumentException("delegate has no invoke method", nameof(detour));

        var parameters = invoke.GetParameters();
        var dynamicParameters = new Type[parameters.Length + 1];
        dynamicParameters[0] = typeof(InvocationContext);
        for (var i = 0; i < parameters.Length; ++i)
        {
            dynamicParameters[i + 1] = parameters[i].ParameterType;
        }

        var method = new DynamicMethod(
            $"{typeof(TDelegate).Name}_{label}",
            invoke.ReturnType,
            dynamicParameters,
            typeof(ObjectHookInvocationLogger).Module,
            true);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, InvocationContext.LogFirstHitMethod);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, InvocationContext.DetourField);
        il.Emit(OpCodes.Castclass, typeof(TDelegate));
        for (var i = 0; i < parameters.Length; ++i)
        {
            EmitLoadArgument(il, i + 1);
        }

        il.Emit(OpCodes.Callvirt, invoke);
        il.Emit(OpCodes.Ret);

        var context = new InvocationContext(this, label, detour);
        var wrappedDetour = (TDelegate)method.CreateDelegate(typeof(TDelegate), context);
        _wrappedDetours.Add(wrappedDetour);
        return wrappedDetour;
    }

    private static void EmitLoadArgument(ILGenerator il, int index)
    {
        switch (index)
        {
            case 0:
                il.Emit(OpCodes.Ldarg_0);
                break;
            case 1:
                il.Emit(OpCodes.Ldarg_1);
                break;
            case 2:
                il.Emit(OpCodes.Ldarg_2);
                break;
            case 3:
                il.Emit(OpCodes.Ldarg_3);
                break;
            default:
                if (index <= byte.MaxValue)
                {
                    il.Emit(OpCodes.Ldarg_S, (byte)index);
                }
                else
                {
                    il.Emit(OpCodes.Ldarg, (short)index);
                }

                break;
        }
    }

    private sealed class InvocationContext(ObjectHookInvocationLogger owner, string label, Delegate detour)
    {
        public static readonly FieldInfo DetourField =
            typeof(InvocationContext).GetField(nameof(Detour))!;

        public static readonly MethodInfo LogFirstHitMethod =
            typeof(InvocationContext).GetMethod(nameof(LogFirstHit))!;

        public readonly Delegate Detour = detour;

        private readonly ObjectHookInvocationLogger _owner = owner;
        private readonly string _label = label;
        private int _logged;

        public void LogFirstHit()
        {
            if (Interlocked.Exchange(ref _logged, 1) == 0)
            {
                _owner._logger.LogDebug("object hook first hit {Label}", _label);
            }
        }
    }
}
