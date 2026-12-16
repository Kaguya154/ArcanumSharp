using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using ArcanumSharp;

static void Assert(bool pass)
{
    if (!pass) throw new Exception("Assertion failed");
}

string Read(string path) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, path));
var cases = JsonNode.Parse(Read("cases.json"))!.AsArray();
foreach (var item in cases)
{
    var row = item!;
    var limits = new Limits(
        Gas: (int?)row["gas"] ?? 1000000,
        PerTick: (int?)row["perTick"] ?? 20000);
    var vm = new Machine(row["code"]!.ToJsonString(), limits) { Observed = new() };
    string? error = null;
    try
    {
        while (!vm.Done && vm.Tick < 10) vm.Advance(default);
    }
    catch (TrapException t) { error = t.Message; }
    Console.WriteLine($"{vm.Tick} {error ?? "completed"}");
    Assert(vm.Tick == (int)row["tick"]! && error == (string?)row["error"]);
    Assert(vm.Done == (error == null));
    if (row["values"] is JsonObject values)
        foreach (var (id, value) in values)
            Assert(vm.Observed[id].ToString() == (string?)value);
}

var input = cases[2]!["code"]!.DeepClone();
var ops = input["instructions"]!.AsArray();
ops[0] = JsonNode.Parse(
    """{"op":"HOST","type":"Int","args":[],"name":"input","nodeId":"read","dst":0}""");
ops[1] = JsonNode.Parse(
    """{"op":"HOST","type":"Void","args":[0],"name":"output","nodeId":"write"}""");
var program = input.ToJsonString();
var api = new Dictionary<string, Signature>
{
    ["input"] = Signature.ReadInt,
    ["output"] = Signature.EmitInt
};
var snapshot = new Dictionary<string, System.Numerics.BigInteger> { ["input"] = 42 };
var machine = new Machine(program, api: api);
Assert(machine.Advance(snapshot) is [{ Name: "output", Argument: var n }] && n == 42);
Assert(machine.Done);

void Reject(string json)
{
    try { _ = new Machine(json); }
    catch (InvalidDataException) { return; }
    throw new Exception("Invalid bytecode accepted");
}
Reject(program);
foreach (var name in new[] { "FORK", "JOIN", "SUBSCRIBE", "UNSUBSCRIBE", "FIELD" })
    Reject(cases[2]!["code"]!.ToJsonString().Replace("\"WAIT\"", $"\"{name}\""));
var cross = cases[0]!["code"]!.DeepClone();
cross["instructions"]![10] = JsonNode.Parse(
    """{"op":"ADD","type":"Int","dst":0,"args":[0,1],"nodeId":"n10"}""");
Reject(cross.ToJsonString());
Console.WriteLine("PASS: parity, host binding, invalid opcodes, block-local registers");
