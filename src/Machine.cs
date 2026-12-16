// ARCANUM v1 single-task interpreter. See LICENSE.
namespace ArcanumSharp;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

public sealed class TrapException(string code) : Exception(code);
public sealed record Limits(
    int Gas = 1000000,
    int PerTick = 20000,
    int Lifetime = 1800,
    int Depth = 96,
    int HostCalls = 8,
    int ArrayCells = 16384);

public enum Signature { ReadInt, EmitInt, Emit }
public sealed record Command(string Name, BigInteger? Argument);

public sealed class Machine
{
    private sealed class Frame(Function fn, object[] args, int? destination)
    {
        internal int Pc = fn.Entry;
        internal readonly object[] Slots = args.Concat(new object[
            fn.Slots.Length - args.Length]).ToArray();
        internal readonly object[] Registers = new object[fn.Registers];
        internal readonly int? Destination = destination;
    }

    private readonly Stack<Frame> stack = new();
    private readonly Limits limits;
    private readonly Code code;
    private int gas;
    private int cells;
    private long wake;
    private bool failed;
    public int Tick { get; private set; }
    public bool Done => stack.Count == 0 && !failed;
    internal Dictionary<string, object>? Observed { get; init; }

    public Machine(
        string json,
        Limits? budget = null,
        IReadOnlyDictionary<string, Signature>? api = null)
    {
        code = Loader.Load(json, api == null ? new Dictionary<string, Signature>()
            : new Dictionary<string, Signature>(api, StringComparer.Ordinal));
        limits = budget ?? new();
        gas = limits.Gas;
        stack.Push(new(code.Functions[code.Entry], [], null));
    }

    public IReadOnlyList<Command> Advance(
        IReadOnlyDictionary<string, BigInteger>? snapshot = null)
    {
        if (failed || Done) throw new InvalidOperationException();
        failed = true;
        if (Tick >= limits.Lifetime) throw new TrapException("LIFETIME_LIMIT");
        Tick++;
        if (limits.PerTick <= 0) throw new TrapException("TICK_LIMIT");
        if (limits.Depth <= 0) throw new TrapException("DEPTH_LIMIT");
        var batch = new List<Command>();
        int calls = 0;
        for (int n = 0; n < limits.PerTick && Tick >= wake && stack.Count > 0; n++)
        {
            var frame = stack.Peek();
            var op = code.Instructions[frame.Pc++];
            var args = op.Args.Select(i => frame.Registers[i]).ToArray();
            Charge(op, args);
            if (op.Kind == "HOST" && ++calls > limits.HostCalls)
                throw new TrapException("HOST_LIMIT");
            var value = Execute(op, args, (snapshot, batch));
            if (value is BigInteger number && BigInteger.Abs(number).GetBitLength() > 4096)
                throw new TrapException("INT_LIMIT");
            if (value != null && op.Dst is int dst)
            {
                frame.Registers[dst] = value;
                if (Observed != null) Observed[op.NodeId] = value;
            }
        }
        failed = false;
        return batch;
    }

    private void Charge(Op op, object[] args)
    {
        static int Words(BigInteger n) =>
            Math.Max(1, (int)(BigInteger.Abs(n).GetBitLength() + 63) / 64);
        int cost = 1;
        if (op.Kind == "CONST" && op.Type == "Int")
        {
            int words = (op.Literal.GetString()!.Length + 18) / 19;
            cost = words * words;
        }
        else if (op.Kind is "MUL" or "DIV" or "MOD")
            cost = Words((BigInteger)args[0]) * Words((BigInteger)args[1]);
        else cost += args.OfType<BigInteger>().Sum(v => Words(v) - 1);
        if (op.Kind == "ARRAY") cost += args.Length;
        if (op.Callee is int index)
        {
            var f = code.Functions[index];
            cost += args.Length + (f.Slots.Length + f.Registers + 31) / 32;
        }
        if (gas < cost) throw new TrapException("GAS_LIMIT");
        gas -= cost;
    }

    private object? Execute(
        Op op,
        object[] a,
        (IReadOnlyDictionary<string, BigInteger>? State, List<Command> Batch) host)
    {
        var f = stack.Peek();
        BigInteger I(int i) => (BigInteger)a[i];
        List<object> ArrayArg() => (List<object>)a[0];
        int Index() => I(1) >= 0 && I(1) < ArrayArg().Count
            ? (int)I(1) : throw new TrapException("ARRAY_BOUNDS");
        void Jump(int i)
        {
            Array.Clear(f.Registers);
            f.Pc = op.Targets![i];
        }
        switch (op.Kind)
        {
            case "CONST":
                return op.Type == "Bool" ? op.Literal.GetBoolean()
                    : BigInteger.Parse(op.Literal.GetString()!, CultureInfo.InvariantCulture);
            case "LOAD": return f.Slots[op.Slot!.Value];
            case "STORE": f.Slots[op.Slot!.Value] = a[0]; break;
            case "NEG": return -I(0);
            case "NOT": return !(bool)a[0];
            case "AND": return (bool)a[0] && (bool)a[1];
            case "OR": return (bool)a[0] || (bool)a[1];
            case "ADD": return I(0) + I(1);
            case "SUB": return I(0) - I(1);
            case "MUL": return I(0) * I(1);
            case "DIV":
            case "MOD":
                if (I(1).IsZero) throw new TrapException("DIV_BY_ZERO");
                return op.Kind == "DIV" ? I(0) / I(1) : I(0) % I(1);
            case "EQ": return Equals(a[0], a[1]);
            case "NE": return !Equals(a[0], a[1]);
            case "LT": return I(0) < I(1);
            case "LE": return I(0) <= I(1);
            case "GT": return I(0) > I(1);
            case "GE": return I(0) >= I(1);
            case "ARRAY":
                if ((cells += 1 + a.Length) > limits.ArrayCells)
                    throw new TrapException("HEAP_LIMIT");
                return new List<object>(a);
            case "LEN": return new BigInteger(ArrayArg().Count);
            case "GET": return ArrayArg()[Index()];
            case "SET": ArrayArg()[Index()] = a[2]; break;
            case "PUSH":
                if (++cells > limits.ArrayCells) throw new TrapException("HEAP_LIMIT");
                ArrayArg().Add(a[1]);
                break;
            case "WAIT":
                if (I(0).Sign < 0) throw new TrapException("WAIT_RANGE");
                wake = Tick + (long)BigInteger.Clamp(I(0), 1, int.MaxValue);
                break;
            case "JUMP": Jump(0); break;
            case "BRANCH": Jump((bool)a[0] ? 0 : 1); break;
            case "CALL":
                if (stack.Count >= limits.Depth) throw new TrapException("DEPTH_LIMIT");
                stack.Push(new(code.Functions[op.Callee!.Value], a, op.Dst));
                break;
            case "RET":
                stack.Pop();
                if (f.Destination is int dst) stack.Peek().Registers[dst] = a[0];
                break;
            case "HOST":
                if (op.Type == "Int")
                {
                    if (host.State == null || !host.State.TryGetValue(op.Name!, out var value))
                        throw new TrapException("HOST_RESULT");
                    return value;
                }
                host.Batch.Add(new(op.Name!, a.Length == 0 ? null : I(0)));
                break;
            default: throw new InvalidOperationException();
        }
        return null;
    }
}
