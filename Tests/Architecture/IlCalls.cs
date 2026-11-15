using System.Reflection;
using System.Reflection.Emit;

namespace Tests.Architecture;

/// <summary>
/// Reads method bodies for the members they use: methods called (<c>call</c>, <c>callvirt</c>, <c>newobj</c>) or
/// turned into delegates (<c>ldftn</c>, <c>ldvirtftn</c>), and static fields read or written (<c>ldsfld</c>,
/// <c>ldsflda</c>, <c>stsfld</c>). Instance fields, types and strings are skipped.
/// </summary>
public static class IlCalls
{
    public const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic
        | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private const byte TwoBytePrefix = 0xFE;

    private static readonly OpCode?[] OneByteOpCodes = new OpCode?[0x100];
    private static readonly OpCode?[] TwoByteOpCodes = new OpCode?[0x100];

    private static readonly HashSet<OpCode> Reported =
    [
        OpCodes.Call, OpCodes.Callvirt, OpCodes.Newobj, OpCodes.Ldftn, OpCodes.Ldvirtftn,
        OpCodes.Ldsfld, OpCodes.Ldsflda, OpCodes.Stsfld,
    ];

    static IlCalls()
    {
        foreach (FieldInfo field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
        {
            OpCode opCode = (OpCode)field.GetValue(null)!;
            ushort value = unchecked((ushort)opCode.Value);
            if (opCode.Size == 1)
            {
                OneByteOpCodes[value] = opCode;
            }
            else
            {
                TwoByteOpCodes[value & 0xFF] = opCode;
            }
        }
    }

    /// <summary>
    /// Every method and constructor (static ones included, so static field initializers too) of the type and of
    /// the types nested in it, which hold the bodies of its lambdas, iterators and async methods.
    /// </summary>
    public static IEnumerable<MethodBase> MethodsOf(Type type)
    {
        return type.GetMethods(Declared)
            .Concat<MethodBase>(type.GetConstructors(Declared))
            .Concat(type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic).SelectMany(MethodsOf));
    }

    /// <summary>The members used by every method of <see cref="MethodsOf"/>.</summary>
    public static IEnumerable<MemberInfo> OfType(Type type)
    {
        return MethodsOf(type).SelectMany(Of);
    }

    /// <summary>The members used by this method's own body, in order, repeated as often as they are used.</summary>
    public static IEnumerable<MemberInfo> Of(MethodBase method)
    {
        return WithOpCodes(method).Select(use => use.Member);
    }

    /// <summary>As <see cref="Of"/>, with the instruction of each use (a call or a delegate creation, say).</summary>
    public static IEnumerable<(OpCode OpCode, MemberInfo Member)> WithOpCodes(MethodBase method)
    {
        byte[]? il = method.GetMethodBody()?.GetILAsByteArray();
        if (il == null)
        {
            yield break;
        }

        Type[]? typeArguments = method.DeclaringType is { IsGenericType: true } declaringType
            ? declaringType.GetGenericArguments()
            : null;
        Type[]? methodArguments = method is MethodInfo { IsGenericMethod: true }
            ? method.GetGenericArguments()
            : null;

        int position = 0;
        while (position < il.Length)
        {
            OpCode opCode = il[position] == TwoBytePrefix
                ? TwoByteOpCodes[il[position + 1]] ?? throw UnknownOpCode(method, position)
                : OneByteOpCodes[il[position]] ?? throw UnknownOpCode(method, position);
            position += opCode.Size;

            if (Reported.Contains(opCode))
            {
                int token = BitConverter.ToInt32(il, position);
                MemberInfo? member = method.Module.ResolveMember(token, typeArguments, methodArguments);
                if (member != null)
                {
                    yield return (opCode, member);
                }
            }

            position += OperandSize(opCode.OperandType, il, position);
        }

        if (position != il.Length)
        {
            throw new InvalidOperationException(
                $"The last instruction ends past the IL of {method.DeclaringType?.FullName}.{method.Name}");
        }
    }

    private static int OperandSize(OperandType operandType, byte[] il, int position)
    {
        return operandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod
                or OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType
                or OperandType.ShortInlineR => 4,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, position),
            _ => throw new NotSupportedException($"Operand type {operandType}"),
        };
    }

    private static InvalidOperationException UnknownOpCode(MethodBase method, int position)
    {
        return new InvalidOperationException(
            $"Unknown opcode at IL_{position:x4} in {method.DeclaringType?.FullName}.{method.Name}");
    }
}
