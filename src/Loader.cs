// Port of ARCANUM v1. See LICENSE and README.md.
namespace ArcanumSharp;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

internal sealed record Slot(string Name, string Type);
internal sealed record Function(
    string Id,
    string Name,
    string Kind,
    [property: JsonRequired] int Entry,
    int[] Blocks,
    string Result,
    Slot[] Slots,
    [property: JsonRequired] int ParamCount,
    [property: JsonRequired] int Registers);
internal sealed record Op(
    string NodeId,
    [property: JsonPropertyName("op")] string Kind,
    string Type,
    int[] Args,
    int? Dst = null,
    int? Slot = null,
    string? Name = null,
    int? Callee = null,
    int[]? Targets = null,
    JsonElement Literal = default,
    JsonElement Span = default);
internal sealed record Code(
    [property: JsonRequired] int Version,
    [property: JsonRequired] int Entry,
    long Mana,
    Function[] Functions,
    Op[] Instructions);

internal static partial class Loader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [GeneratedRegex(@"\A(0|-?[1-9][0-9]*)\z")]
    private static partial Regex IntegerPattern();

    private static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("INVALID_BYTECODE");
    }

    private static bool Data(string type) =>
        type is "Int" or "Bool" or "Array<Int>" or "Array<Bool>";

    internal static Code Load(string json, IReadOnlyDictionary<string, Signature> api)
    {
        Check(json != null && json.Length <= 1_000_000);
        try
        {
            var code = JsonSerializer.Deserialize<Code>(json!, Options)!;
            Check(code.Version == 1 && code.Mana is > 0 and <= 9007199254740991);
            var fs = code.Functions;
            Check(fs.Length is > 0 and <= 128 && fs[code.Entry].Kind == "spell");
            Check(code.Instructions.Length is > 0 and <= 8192 && fs[0].Blocks[0] == 0);
            Check(fs.Select(f => f.Id).Distinct().Count() == fs.Length);
            var ids = new HashSet<string>();
            for (var i = 0; i < fs.Length; i++)
            {
                var f = fs[i];
                Check(!string.IsNullOrEmpty(f.Id) && !string.IsNullOrEmpty(f.Name));
                Check(i == code.Entry
                    ? f.Kind == "spell" && f.ParamCount == 0 && f.Result == "Void"
                    : f.Kind == "function" && (Data(f.Result) || f.Result == "Void"));
                Check(f.Slots.Length <= 128 && f.ParamCount >= 0 && f.ParamCount <= f.Slots.Length);
                Check(f.Slots.All(s => Data(s.Type) && !string.IsNullOrEmpty(s.Name)));
                Check(f.Blocks.Length <= 256 && f.Blocks.Contains(f.Entry));
                var end = i + 1 < fs.Length ? fs[i + 1].Blocks[0] : code.Instructions.Length;
                var max = 0;
                var edges = new Dictionary<int, Op>();
                foreach (var start in f.Blocks.Reverse())
                {
                    Check(start >= 0 && start < end && end <= code.Instructions.Length);
                    var regs = new List<string>();
                    for (int pc = start; pc < end; pc++)
                    {
                        var ins = code.Instructions[pc];
                        Check(!string.IsNullOrEmpty(ins.NodeId) && ids.Add(ins.NodeId));
                        Check((ins.Kind is "RET" or "JUMP" or "BRANCH") == (pc == end - 1));
                        var args = ins.Args.Select(r => regs[r]).ToArray();
                        Check(Result(code, f, (ins, args, api)) == ins.Type);
                        if (ins.Type == "Void") Check(ins.Dst == null);
                        else
                        {
                            Check(ins.Dst == regs.Count);
                            regs.Add(ins.Type);
                        }
                    }
                    edges[start] = code.Instructions[end - 1];
                    max = Math.Max(max, regs.Count);
                    end = start;
                }
                Check(max == f.Registers);
                CheckSlots(code, f, edges);
            }
            return code;
        }
        catch (Exception e) when (e is JsonException or NullReferenceException
            or IndexOutOfRangeException or ArgumentException or InvalidOperationException)
        {
            throw new InvalidDataException("INVALID_BYTECODE", e);
        }
    }

    // A local must be written on every incoming path, including loop entry.
    private static void CheckSlots(Code code, Function f, Dictionary<int, Op> edges)
    {
        var states = new Dictionary<int, HashSet<int>>();
        states[f.Entry] = Enumerable.Range(0, f.ParamCount).ToHashSet();
        var queue = new Queue<int>();
        queue.Enqueue(f.Entry);
        while (queue.TryDequeue(out int start))
        {
            var written = new HashSet<int>(states[start]);
            var last = edges[start];
            for (int pc = start; ; pc++)
            {
                var ins = code.Instructions[pc];
                if (ins.Kind == "LOAD") Check(written.Contains(ins.Slot!.Value));
                if (ins.Kind == "STORE") written.Add(ins.Slot!.Value);
                if (ReferenceEquals(last, ins)) break;
            }
            foreach (int target in last.Targets ?? [])
            {
                if (states.TryGetValue(target, out var old))
                {
                    if (old.IsSubsetOf(written)) continue;
                    old.IntersectWith(written);
                }
                else states[target] = new(written);
                queue.Enqueue(target);
            }
        }
    }

    private static string Result(
        Code code,
        Function f,
        (Op Ins, string[] Args, IReadOnlyDictionary<string, Signature> Api) input)
    {
        var (x, a, api) = input;
        var k = x.Kind;
        Check((k is "LOAD" or "STORE") == x.Slot.HasValue);
        Check((k == "HOST") == (x.Name != null));
        Check((k == "CALL") == x.Callee.HasValue);
        Check((k == "CONST") == (x.Literal.ValueKind != JsonValueKind.Undefined));
        int count = k == "BRANCH" ? 2 : k == "JUMP" ? 1 : 0;
        Check(count == 0 ? x.Targets == null :
            x.Targets?.Length == count && x.Targets.All(f.Blocks.Contains));
        var slot = x.Slot is int s ? f.Slots[s].Type : null;
        var fn = x.Callee is int c ? code.Functions[c] : null;
        return k switch
        {
            "CONST" when a.Length == 0 && x.Literal.ValueKind is
                JsonValueKind.True or JsonValueKind.False => "Bool",
            "CONST" when a.Length == 0 && x.Literal.GetString() is { Length: <= 1235 } n
                && IntegerPattern().IsMatch(n) => "Int",
            "LOAD" when a.Length == 0 => slot!,
            "STORE" when a is [var t] && t == slot => "Void",
            "NEG" when a is ["Int"] => "Int",
            "NOT" when a is ["Bool"] => "Bool",
            "AND" or "OR" when a is ["Bool", "Bool"] => "Bool",
            "ADD" or "SUB" or "MUL" or "DIV" or "MOD" when a is ["Int", "Int"] => "Int",
            "EQ" or "NE" when a is ["Bool", "Bool"] => "Bool",
            "EQ" or "NE" or "GT" or "GE" or "LT" or "LE" when a is ["Int", "Int"] => "Bool",
            "ARRAY" when Data(x.Type) && x.Type.StartsWith("Array<")
                && a.All(t => x.Type == $"Array<{t}>") => x.Type,
            "GET" when a is [var arr, "Int"] && arr.StartsWith("Array<") => arr[6..^1],
            "SET" when a is [var b, "Int", var v] && b == $"Array<{v}>" => "Void",
            "PUSH" when a is [var d, var u] && d == $"Array<{u}>" => "Void",
            "LEN" when a is [var l] && l.StartsWith("Array<") => "Int",
            "JUMP" when a is [] => "Void",
            "BRANCH" when a is ["Bool"] => "Void",
            "WAIT" when a is ["Int"] => "Void",
            "CALL" when fn!.Kind == "function" && a.SequenceEqual(
                fn.Slots.Take(fn.ParamCount).Select(s => s.Type)) => fn.Result,
            "RET" when (f.Result == "Void" ? a is [] : a is [var r] && r == f.Result)
                => "Void",
            "HOST" when !string.IsNullOrWhiteSpace(x.Name) &&
                api.TryGetValue(x.Name, out var signature) => (signature, a) switch
            {
                (Signature.ReadInt, []) => "Int",
                (Signature.EmitInt, ["Int"]) or (Signature.Emit, []) => "Void",
                _ => throw new InvalidDataException("Unsupported HOST signature")
            },
            _ => throw new InvalidDataException($"Unsupported opcode or signature: {k} {x.Name}")
        };
    }
}
