// Test only a fresh synthetic ApiSandbox child. Run on an isolated host
// because EventWebServer can listen on all network interfaces.
import assert from 'node:assert/strict'
import {spawn} from 'node:child_process'
import {once} from 'node:events'
import {existsSync,mkdtempSync,rmSync,mkdirSync,rmdirSync,writeFileSync,unlinkSync} from 'node:fs'
import {createServer} from 'node:net'
import {tmpdir} from 'node:os'
import {join,resolve} from 'node:path'
import {setTimeout as wait} from 'node:timers/promises'

const dll=resolve(import.meta.dirname,'bin/Debug/net9.0/ApiSandbox.dll')
assert.ok(existsSync(dll),'Build ApiSandbox in Debug first')
const environmentToken=crypto.randomUUID()
const data=mkdtempSync(join(tmpdir(),'fpv-discarded-'))

async function sandbox(test,directory=data,...options) {
  const socket=createServer().listen(0,'127.0.0.1')
  await once(socket,'listening')
  const {port}=socket.address()
  socket.close()
  await once(socket,'close')
  const child=spawn('dotnet',[dll,'--port',String(port),'--data',directory,...options],{cwd:directory,stdio:'inherit',env:{...process.env,FPV_API_TOKEN:environmentToken}})
  try {
    await once(child,'spawn')
    const request=async(path,method='GET',body,status=200,token)=>{
      const res=await fetch('http://localhost:'+port+path,{method,redirect:'error',signal:AbortSignal.timeout(10000),
        headers:{'content-type':'application/json',...(token?{Authorization:'Bearer '+token}:{})},body:JSON.stringify(body)})
      assert.equal(res.status,status,path+' '+res.status)
      return res.ok ? res.json() : res.text()
    }
    const api=(path,...args)=>request('/api/v1/'+path,...args)
    let info
    for(let i=0;i<100 && !info && child.exitCode===null;i++) {
      await wait(150)
      info=await api('').catch(()=>null)
    }
    assert.ok(info?.eventId && existsSync(join(directory,'events',info.eventId,'Event.json')))
    await test(api,info.eventId,request)
  } finally {
    if (child.exitCode===null && child.kill()) await once(child,'exit')
  }
}

// A normal event has no history dependency, even with a web server running.
const plain = mkdtempSync(join(tmpdir(), 'fpv-plain-'))
try {
  await sandbox(async (api, eventId) => {
    const [one, two] = (await api('meeting')).races.filter(r => r.state === 'finished')
    await api('races/' + one.id + '/reset', 'POST', {})
    await api('races/' + two.id, 'DELETE')
    assert.ok(!existsSync(join(plain, 'events', eventId, 'Discarded')))
    assert.deepEqual(await api('meeting/discarded'), [])
  }, plain)
} finally {
  rmSync(plain, {recursive:true, force:true})
}

// A manual draw can be enrolled before racing. Require the intended
// event ID so that a delayed request cannot opt in a different event.
const enable = 'meeting/history/enable'
const early = mkdtempSync(join(tmpdir(), 'fpv-early-'))
try {
  await sandbox(async (api, eventId) => {
    const dir = join(early, 'events', eventId, 'Discarded')
    const before = await api('')
    assert.equal(before.historyEnabled, false)
    assert.equal(before.historyStartedLate, false)
    const user = await api('users', 'POST', {name:'Timing desk', password:crypto.randomUUID(), role:'operator'}, 201)
    const {key} = await api('users/'+user.id+'/keys', 'POST', {label:'Desk'}, 201)
    await api('users/'+user.id, 'PATCH', {role:'seeder'})
    await api(enable, 'POST', {eventId}, 403, key)
    await api(enable, 'POST', {}, 400, environmentToken)
    await api(enable, 'POST', {eventId:crypto.randomUUID()}, 409, environmentToken)
    assert.ok(!existsSync(dir))
    writeFileSync(dir, 'blocked', {flag:'wx'})
    await api(enable, 'POST', {eventId}, 409, environmentToken)
    assert.equal((await api('')).historyEnabled, false)
    assert.equal((await api('')).historyErrors, 0)
    unlinkSync(dir)
    await api('users/'+user.id, 'PATCH', {role:'operator'})
    assert.equal((await api('', 'GET', undefined, 200, key)).role, 'operator')
    const expected = {eventId, historyEnabled:true, historyStartedLate:false}
    assert.deepEqual(await api(enable, 'POST', {eventId}, 200, key), expected)
    assert.ok(existsSync(dir))
    assert.equal((await api('')).capabilities.discardedRaces, 1)
    const race = (await api('meeting')).races.find(r=>r.state==='pending')
    await api('race-control/current', 'PUT', {raceId:race.id})
    await api('race-control/start', 'POST', {})
    await api('race-control/stop', 'POST', {})
    assert.deepEqual(await api(enable, 'POST', {eventId}, 200, environmentToken), expected)
    await api('races/'+race.id+'/reset', 'POST', {})
    assert.equal((await api('meeting/discarded')).length, 1)
  }, early, '--unstarted')
  await sandbox(async (api, eventId) => {
    const info = await api('')
    assert.equal(info.historyEnabled, true)
    assert.equal(info.historyStartedLate, false)
    assert.deepEqual(await api(enable, 'POST', {eventId}), {eventId, historyEnabled:true, historyStartedLate:false})
    assert.equal((await api('meeting/discarded')).length, 1)
  }, early)
} finally {
  rmSync(early, {recursive:true, force:true})
}

// The default sandbox has two finished races. A late opt-in preserves
// their results but cannot recreate edits made before the request.
const late = mkdtempSync(join(tmpdir(), 'fpv-late-'))
try {
  await sandbox(async (api, eventId) => {
    const [one, two] = (await api('meeting')).races.filter(r=>r.state==='finished')
    await api('races/'+one.id+'/reset', 'POST', {})
    assert.equal((await api('')).historyEnabled, false)
    const expected = {eventId, historyEnabled:true, historyStartedLate:true}
    assert.deepEqual(await api(enable, 'POST', {eventId}, 200, environmentToken), expected)
    assert.deepEqual(await api('meeting/discarded'), [])
    const root = 'races/'+two.id
    assert.deepEqual(await api(root), two)
    const info = await api('')
    assert.equal(info.historyStartedLate, true)
    if (info.capabilities.correctionHistory) {
      const lap = two.laps.find(l=>l.valid && l.number>0)
      await api(root+'/detections/'+lap.detectionId, 'PATCH', {valid:false})
      assert.deepEqual((await api('meeting/corrections')).map(c=>c.phase).sort(), ['after','before'])
    }
    await api(root+'/reset', 'POST', {})
    assert.deepEqual(await api(enable, 'POST', {eventId}), expected)
  }, late)
  await sandbox(async (api, eventId) => {
    const info = await api('')
    assert.equal(info.historyEnabled, true)
    assert.equal(info.historyStartedLate, true)
    assert.deepEqual(await api(enable, 'POST', {eventId}), {eventId, historyEnabled:true, historyStartedLate:true})
    assert.equal((await api('meeting/discarded')).length, 1)
  }, late)
} finally {
  rmSync(late, {recursive:true, force:true})
}

const reset = mkdtempSync(join(tmpdir(), 'fpv-reset-'))
try {
  await sandbox(async api => {
    for (const race of (await api('meeting')).races.filter(r=>r.state==='finished'))
      await api('races/'+race.id+'/reset', 'POST', {})
    assert.equal((await api('')).historyEnabled, false)
  }, reset)
  await sandbox(async (api, eventId) => {
    assert.ok((await api('meeting')).races.every(r=>r.state==='pending'))
    assert.equal((await api(enable, 'POST', {eventId})).historyStartedLate, true)
    assert.deepEqual(await api('meeting/discarded'), [])
  }, reset)
} finally {
  rmSync(reset, {recursive:true, force:true})
}

let snapshots, raceId, attempt
try {
  await sandbox(async (api, eventId, request) => {
    assert.equal((await api('')).historyErrors, 0)
    const blocked = join(data, 'events', eventId, 'Discarded')
    assert.equal((await api('')).capabilities.discardedRaces, undefined)
    assert.ok(!existsSync(blocked))
    mkdirSync(blocked) // explicit event-local opt-in, as with a guarded transfer
    assert.equal((await api('')).capabilities.discardedRaces, 1)
    assert.deepEqual(await api('meeting/discarded'), [])
    const [reset, removed] = (await api('meeting')).races.filter(r => r.state === 'finished')
    raceId = reset.id
    const root = 'races/' + raceId
    const crossings = await api(root + '/detections')
    assert.ok(crossings.length > 0)
    // Fail the snapshot write before any destructive change.
    rmdirSync(blocked)
    writeFileSync(blocked, 'blocked', {flag:'wx'})
    await api(enable, 'POST', {eventId}, 409)
    assert.equal((await api('')).capabilities.discardedRaces, undefined)
    await api(root + '/reset', 'POST', {}, 500)
    await api('races/' + removed.id, 'DELETE', undefined, 500)
    assert.equal((await api('')).historyErrors, 2)
    assert.deepEqual(await api(root), reset)
    assert.deepEqual(await api('races/' + removed.id), removed)
    unlinkSync(blocked)
    const cleared = await api(root + '/reset', 'POST', {})
    assert.equal(cleared.laps.length, 0)
    assert.equal(cleared.attemptId, null)
    await api(root + '/reset', 'POST', {}) // Resetting an empty heat adds no evidence.
    await api('races/' + removed.id, 'DELETE')
    assert.equal((await api('')).historyErrors, 2)
    snapshots = await api('meeting/discarded')
    assert.equal(snapshots.length, 2)
    const first = snapshots.find(s => s.operation === 'reset')
    const second = snapshots.find(s => s.operation === 'removed')
    assert.equal(first.eventId, eventId)
    assert.notEqual(first.snapshotId, second.snapshotId)
    assert.deepEqual(first.race, reset)
    assert.deepEqual(first.detections, crossings)
    assert.deepEqual(second.race, removed)
    await request('/events/' + eventId + '/Discarded/' + first.snapshotId + '.json', 'GET', undefined, 404)
    assert.ok(!(await api('meeting')).races.some(r => r.id === removed.id))
    await api('race-control/current', 'PUT', {raceId})
    await api('race-control/start', 'POST', {})
    await api('race-control/stop', 'POST', {})
    attempt = await api(root)
    assert.ok(attempt.attemptId && attempt.timingSessionId)
    assert.equal(attempt.attemptNumber, 2)
  })
  await sandbox(async api => {
    assert.equal((await api('')).historyErrors, 0)
    assert.deepEqual(await api('meeting/discarded'), snapshots)
    const root = 'races/' + raceId
    const saved = await api(root)
    assert.equal(saved.attemptId, attempt.attemptId)
    assert.equal(saved.timingSessionId, attempt.timingSessionId)
    assert.equal(saved.attemptNumber, 2)
    await api(root + '/reset', 'POST', {})
    const all = await api('meeting/discarded')
    assert.deepEqual(all.slice(0, 2), snapshots)
    assert.equal(all.length, 3)
    assert.deepEqual(all[2].race, saved)
  })
} finally {
  rmSync(data, {recursive:true, force:true})
}
