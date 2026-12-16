# ArcanumSharp

Unofficial C# port of the ARCANUM v1 single-task VM subset for .NET 8.
No engine or JavaScript runtime is needed. Licensed under MIT, see [LICENSE](LICENSE).

Adapted from [kijinseija114/ARCANUM](https://github.com/kijinseija114/ARCANUM/tree/a46ddb90b38c35a1d03cf76a40296f77232b8015)
at a46ddb90b38c35a1d03cf76a40296f77232b8015. The upstream MIT text is in LICENSE.
See docs/ISA.md, src/bytecode, src/contracts, src/vm and tests/vm at that revision.

## Compatibility

| v1 feature | Scope |
| --- | --- |
| Bytecode JSON | One zero-argument Void spell and functions, absolute block PCs, sequential block-local registers, initialized slots. Source spans ignored. |
| Int and Bool | Canonical decimal BigInteger, 4096 magnitude bits, signed division truncates toward zero, remainder follows dividend. CONST LOAD STORE NEG NOT ADD SUB MUL DIV MOD EQ NE LT LE GT GE AND OR. |
| Arrays | ARRAY GET SET LEN PUSH for Int and Bool. Calls share array references. |
| Control | BRANCH JUMP CALL RET WAIT. Tick starts at 1. WAIT resumes after at least one tick. Per-tick quota pauses execution. |
| Limits | Gas weights for supported core instructions, depth, lifetime, per-tick host count. Local cumulative array cell quota includes one cell per array. No upstream heap reclamation or physics mana accounting. |
| Opt-in HOST | Explicit name allowlist. ReadInt() returns Int. Emit() and EmitInt(Int) append commands. No built-in host calls. |
| Rejected on load | FORK JOIN SUBSCRIBE UNSUBSCRIBE FIELD BUILTIN, collision/event and parallel code, Entity and physical HOST calls, other signatures, Float, vectors, colors, nested arrays and other types. |

The loader caps input at 1 million UTF-16 units, 8192 instructions, 128 functions,
256 blocks and 128 slots per function. This is a subset for controlled game content.
Malformed input diagnostics differ from the upstream verifier.

## Build and verify

~~~sh
dotnet build src/ArcanumSharp.csproj -c Release
dotnet run --project tests/ArcanumSharp.Tests.csproj -c Release
~~~

The console test runner exits nonzero on failure. It uses only the SDK and local
framework packs. The original fixtures in tests/cases.json cover signed big integer
arithmetic, calls, shared arrays, loop state, waits, and three traps. For an optional
independent check against the TypeScript VM, check out the upstream revision above
and run `bun tests/oracle.ts /path/to/ARCANUM` from this directory.

## Embed

Reference src/ArcanumSharp.csproj from your .NET project. For a v1 JSON program
using an integer input and output, bind host names at load time.

~~~csharp
using ArcanumSharp;
using System.Collections.Generic;
using System.Numerics;

var api = new Dictionary<string, Signature>
{
    ["input"] = Signature.ReadInt,
    ["output"] = Signature.EmitInt
};
var vm = new Machine(json, api: api);
var snapshot = new Dictionary<string, BigInteger> { ["input"] = 42 };
var commands = vm.Advance(snapshot);
~~~

Advance once per tick until Done. Supply a stable read-only snapshot for that tick.
Validate the entire returned batch before applying side effects. A trap discards
the current batch and makes that machine unusable. Earlier ticks remain committed.
The caller owns scheduling and persistence. See tests/Program.cs for a working sample.
