// Test only a fresh synthetic ApiSandbox child. Run on an isolated host
// because EventWebServer can listen on all network interfaces.
import assert from 'node:assert/strict'
import {spawn} from 'node:child_process'
import {once} from 'node:events'
import {existsSync,mkdtempSync,rmSync} from 'node:fs'
import {createServer} from 'node:net'
import {tmpdir} from 'node:os'
import {join,resolve} from 'node:path'
import {setTimeout as wait} from 'node:timers/promises'

const dll=resolve(import.meta.dirname,'bin/Debug/net9.0/ApiSandbox.dll')
assert.ok(existsSync(dll),'Build ApiSandbox in Debug first')
const environmentToken=crypto.randomUUID()
const data=mkdtempSync(join(tmpdir(),'fpv-lap-'))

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

let root, pilot
function checkFinish(race, count) {
  const scored = race.laps.filter(l => l.pilotId === pilot && l.valid && l.number > 0)
  assert.equal(scored.length, count)
  assert.equal(race.results.find(r => r.pilotId === pilot).lapsFinished, count)
}

try {
  await sandbox(async api => {
    const race = (await api('meeting')).races.find(r => r.state === 'finished')
    const lap = race.laps.find(l => l.valid && l.number === 1)
    pilot = lap.pilotId
    root = 'races/' + race.id
    checkFinish(race, 4)
    // Append a detection that belongs between the first and second laps.
    await api(root + '/laps', 'POST', {pilot, anchorDetectionId:lap.detectionId, offsetMs:3000}, 201)
    checkFinish(await api(root), 5)
  })
  await sandbox(async api => checkFinish(await api(root), 5))
} finally {
  rmSync(data, {recursive:true, force:true})
}
