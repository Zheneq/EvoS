using System.Reflection;
using System.Reflection.Emit;
using CentralServer.LobbyServer;
using EvoS.Framework.DataAccess;

namespace Tests.Architecture;

public class IlCallsTest
{
    [Fact]
    public void FindsEveryKindOfUse()
    {
        string[] expected =
        [
            "Target..ctor",
            "Target.AfterOperands",
            "Target.Direct",
            "Target.Handler",
            "Target.InAsync",
            "Target.InInitializer",
            "Target.InLambda",
            "Target.Read",
            "Target.Written",
            "Target.get_Property",
        ];

        Assert.Equal(expected, UsesOfTarget(IlCalls.OfType(typeof(Fixture))));
    }

    [Fact]
    public void OfReadsOnlyTheMethodsOwnBody()
    {
        Assert.Equal(["Target.Direct"], UsesOfTarget(IlCalls.Of(FixtureMethod(nameof(Fixture.Direct)))));
        // The bodies of lambdas and async methods are methods of nested types
        Assert.Empty(UsesOfTarget(IlCalls.Of(FixtureMethod(nameof(Fixture.Lambda)))));
        Assert.Empty(UsesOfTarget(IlCalls.Of(FixtureMethod(nameof(Fixture.Async)))));
    }

    [Fact]
    public void TellsCallsFromDelegateCreation()
    {
        Assert.Equal([OpCodes.Call], UsesOfTarget(nameof(Fixture.Direct)));
        Assert.Equal([OpCodes.Ldftn], UsesOfTarget(nameof(Fixture.MethodGroup)));

        static OpCode[] UsesOfTarget(string method) => IlCalls.WithOpCodes(FixtureMethod(method))
            .Where(use => use.Member.DeclaringType == typeof(Target))
            .Select(use => use.OpCode)
            .ToArray();
    }

    [Fact]
    public void SkipsOperandsOfEverySize()
    {
        Assert.Equal(["Target.AfterOperands"], UsesOfTarget(IlCalls.Of(FixtureMethod(nameof(Fixture.Operands)))));
    }

    [Fact]
    public void ReadsEveryMethodOfTheScannedAssemblies()
    {
        Assembly[] assemblies = [typeof(LobbyServerProtocol).Assembly, typeof(DB).Assembly];

        int uses = assemblies
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.DeclaringType == null)
            .SelectMany(IlCalls.OfType)
            .Count();

        Assert.True(uses > 0);
    }

    private static MethodBase FixtureMethod(string name)
    {
        return typeof(Fixture).GetMethod(name)!;
    }

    private static string[] UsesOfTarget(IEnumerable<MemberInfo> members)
    {
        return members
            .Where(member => member.DeclaringType == typeof(Target))
            .Select(member => $"{nameof(Target)}.{member.Name}")
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>Uses <see cref="Target"/> in every way the reader reports, plus ways it must skip.</summary>
    private class Fixture
    {
        public static readonly int Initialized = Target.InInitializer();

        public void Direct() => Target.Direct();
        public Action Lambda() => () => Target.InLambda();
        public Action MethodGroup() => Target.Handler;
        public int Getter() => new Target().Property;
        public int InstanceField() => new Target().Field;
        public int StaticRead() => Target.Read;
        public void StaticWrite() => Target.Written = 1;

        public async Task Async()
        {
            await Task.Yield();
            Target.InAsync();
        }

        /// <summary>
        /// A call after operands of each size. The constants are made of bytes 0x24, which is no opcode, so a
        /// reader that skips too little of one fails there instead of finding its way back to the call.
        /// </summary>
        public long Operands(int number, string text)
        {
            long value = number switch { 0 => 1, 1 => 2, 2 => 3, 3 => 4, _ => 5 };
            value += 0x24;
            value += 0x24242424;
            value += 0x2424242424242424L;
            double wide = 1.385532704666185e-134;
            float narrow = 3.55924436e-17f;
            if (text == "text" && typeof(Target).IsClass)
            {
                value += (long)(wide + narrow);
            }
            Target.AfterOperands();
            return value;
        }
    }

    private class Target
    {
        public static int Read = 0;
        public static int Written = 0;
        public int Field = 0;
        public int Property => 0;

        public static int InInitializer() => 0;
        public static void Direct() { }
        public static void InLambda() { }
        public static void Handler() { }
        public static void InAsync() { }
        public static void AfterOperands() { }
    }
}
