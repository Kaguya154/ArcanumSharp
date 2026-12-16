import cases from "./cases.json"
import { resolve } from "node:path"
import assert from "node:assert/strict"
const { createVM } = await import(resolve(process.argv[2], "src/vm/index.ts"))
for (const { code, tick, values, gas, perTick, error } of cases) {
  const vm = createVM(code, {entityCount: 0, clearCast() {}}, {gas, perTick})
  vm.start()
  for (let i = 0; i < 10 && vm.status === "running"; i++) vm.tick()
  const state = vm.inspect()
  console.log(state.tick, state.status, state.trap?.code)
  assert.equal(state.trap?.code ?? null, error ?? null)
  assert.equal(state.tick, tick)
  assert.equal(state.status, error ? "trapped" : "completed")
  for (const [id, value] of Object.entries(values ?? {}))
    assert.equal(vm.trace.findLast(x => x.nodeId === id)?.value, value)
}