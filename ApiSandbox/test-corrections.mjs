// Test only a fresh synthetic ApiSandbox child. Run on an isolated host
// because EventWebServer can listen on all network interfaces.
import assert from 'node:assert/strict'
import {spawn} from 'node:child_process'
import {once} from 'node:events'
import {existsSync,mkdtempSync,readFileSync,readdirSync,writeFileSync,unlinkSync,renameSync} from 'node:fs'
import {createServer} from 'node:net'
import {tmpdir} from 'node:os'
import {join,resolve} from 'node:path'
import {setTimeout as wait} from 'node:timers/promises'

const dll=resolve(import.meta.dirname,'bin/Debug/net9.0/ApiSandbox.dll')
assert.ok(existsSync(dll),'Build ApiSandbox in Debug first')
const environmentToken=crypto.randomUUID()
const data=mkdtempSync(join(tmpdir(),'fpv-corrections-'))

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
    const folder=join(directory,'events',info.eventId,'Discarded')
    if (!existsSync(folder)) {
      assert.equal(info.capabilities.correctionHistory,undefined)
      assert.equal(info.capabilities.correctionAttribution,undefined)
      assert.equal(info.historyEnabled,false)
      const enabled=await api('meeting/history/enable','POST',{eventId:info.eventId},200,environmentToken)
      assert.equal(enabled.historyEnabled,true)
      assert.equal(enabled.eventId,info.eventId)
      assert.ok(existsSync(folder))
      const blocked=join(folder,'Corrections')
      writeFileSync(blocked,'blocked')
      assert.equal((await api('')).capabilities.correctionHistory,undefined)
      unlinkSync(blocked)
      info=await api('')
    }
    assert.equal(info.capabilities.correctionHistory,1)
    assert.equal(info.capabilities.correctionAttribution,1)
    await test(api,info.eventId,request)
  } finally {
    if (child.exitCode===null && child.kill()) await once(child,'exit')
  }
}

for (const interrupt of [false,true]) {
  const directory=mkdtempSync(join(tmpdir(),'fpv-interrupt-'))
  let before,root,detectionId
  await sandbox(async(api,eventId)=>{
    const race=(await api('meeting')).races.find(r=>r.state==='finished')
    const lap=race.laps.find(l=>l.valid && l.number>0)
    root='races/'+race.id
    detectionId=lap.detectionId
    const path=root+'/detections/'+detectionId
    const folder=join(directory,'events',eventId,'Discarded','Corrections')
    writeFileSync(folder,'blocked',{flag:'wx'})
    await api(path,'PATCH',{valid:false},500)
    assert.equal((await api('')).historyErrors,1)
    assert.deepEqual(await api(root),race)
    unlinkSync(folder)

    const edit=api(path,'PATCH',{valid:false}).catch(error=>error)
    for(let i=0;i<100 && !existsSync(join(directory,'paused'));i++) await wait(50)
    const id=readFileSync(join(directory,'paused'),'utf8')
    const file=join(folder,readdirSync(folder).find(name=>name.endsWith('.json')))
    before=JSON.parse(readFileSync(file,'utf8'))
    assert.equal(before.correctionId,id)
    assert.equal(before.phase,'before')
    assert.deepEqual(before.race,race)
    if(interrupt) return // terminate child with the edit in flight

    renameSync(folder,folder+'-saved')
    writeFileSync(folder,'blocked',{flag:'wx'})
    writeFileSync(join(directory,'resume'),'')
    const response=await edit
    if(response instanceof Error) throw response
    assert.equal((await api(root)).laps.find(l=>l.detectionId===lap.detectionId).valid,false)
    assert.equal((await api('')).historyErrors,2)
    unlinkSync(folder)
    renameSync(folder+'-saved',folder)
  },directory,'--pause-correction')
  await sandbox(async api=>{
    const restored=await api('meeting/corrections')
    // A UTC timestamp on disk can be served in the venue's local offset.
    assert.equal(Date.parse(restored[0].saved),Date.parse(before.saved))
    assert.deepEqual(restored,[{...before,saved:restored[0].saved}])
    assert.equal((await api('')).historyErrors,0)
    // The event database rounds timestamps on reload. Verify the edit itself
    // by crossing ID and compare the archived evidence in full above.
    const current=await api(root)
    assert.equal(current.laps.find(l=>l.detectionId===detectionId).valid,interrupt)
    const crossings=await api(root+'/detections')
    assert.equal(crossings.find(d=>d.id===detectionId).valid,interrupt)
  },directory)
}

let history,raceId,event
await sandbox(async(api,eventId,request)=>{
  event=eventId
  const meeting=await api('meeting')
  const race=meeting.races.find(r=>r.state==='finished')
  raceId=race.id
  const lap=race.laps.find(l=>l.valid && l.number>0)
  const root='races/'+raceId
  assert.deepEqual(await api('meeting/corrections'),[])
  const password=crypto.randomUUID()
  const user=await api('users','POST',{name:'Review operator',password,role:'operator'},201)
  const {token}=await api('auth/login','POST',{name:user.name,password})
  const {key}=await api('users/'+user.id+'/keys','POST',{label:'Rehearsal'},201)
  assert.ok(token && key)
  const spoof={actor:'Impostor',actorId:crypto.randomUUID(),authVia:'key',source:'marshal'}
  const edit={pilotId:lap.pilotId,invalidate:[lap.detectionId],...spoof}
  const detectionPath=root+'/detections/'+lap.detectionId
  for(const reason of [' ',123,false,[],{},'x'.repeat(241),'one\ntwo','line\u2028break',token,key,environmentToken,'Bearer bogus','ftk_x','fts_','myBearer example','password=bogus','bad\u202Espoof']) {
    const error=await api(root+'/lap-corrections','POST',{...edit,reason},400,token)
    for(const value of [token,key,environmentToken]) assert.ok(!error.includes(value))
  }
  await api(root+'/lap-corrections','POST',{...edit,reason:'One',Reason:'Two'},400,key)
  await api(detectionPath,'PATCH',{valid:false,reason:' '},400,key)
  await api(root+'/laps','POST',{pilot:lap.pilotId,raceTimeMs:500,reason:false},400,key)
  assert.deepEqual(await api('meeting/corrections'),[])
  assert.deepEqual(await api(root),race)
  await api(root+'/lap-corrections','POST',{...edit,reason:'  Gate camera review  '},200,token)
  const checkEditor=(item,authVia,account,reason)=>{
    assert.equal(item.source,'rest')
    assert.equal(item.authVia,authVia)
    assert.equal(item.actorId,account?.id??null)
    assert.equal(item.actor,account?.name??null)
    assert.equal(item.reason,reason)
  }
  await api(root+'/lap-corrections','POST',edit,200,token) // exact replay
  const pair=await api('meeting/corrections')
  assert.equal(pair.length,2)
  pair.forEach(item=>checkEditor(item,'session',user,'Gate camera review'))
  const before=pair.find(p=>p.phase==='before'), after=pair.find(p=>p.phase==='after')
  assert.equal(before.correctionId,after.correctionId)
  assert.notEqual(before.snapshotId,after.snapshotId)
  assert.equal(before.operation,'lap-correction')
  assert.deepEqual(before.race,race)
  assert.deepEqual(after.race,await api(root))
  const detection=p=>p.detections.find(d=>d.id===lap.detectionId)
  assert.equal(detection(before).valid,true)
  assert.equal(detection(after).valid,false)
  assert.equal(detection(after).validityType,'Marshall')
  await request('/events/'+event+'/Discarded/Corrections/'+before.snapshotId+'.json','GET',undefined,404)
  await api(detectionPath,'PATCH',{valid:true},200,key)
  history=await api('meeting/corrections')
  assert.equal(history.length,4)
  assert.deepEqual(history.slice(0,2),pair)
  assert.equal(detection(history.at(-1)).valid,true)
  history.slice(2).forEach(item=>checkEditor(item,'key',user,null))
  await api('users/'+user.id,'PATCH',{name:'New name'})
  await api(detectionPath,'PATCH',{valid:false,...spoof})
  await api(detectionPath,'PATCH',{valid:true,reason:null},200,environmentToken)
  const reason='a'.repeat(240)
  await api(root+'/laps','POST',{pilot:lap.pilotId,anchorDetectionId:lap.detectionId,offsetMs:3000,reason},201,key)
  const duplicate=await api(root+'/laps','POST',{pilot:lap.pilotId,anchorDetectionId:lap.detectionId,offsetMs:3249},201,key)
  assert.deepEqual(duplicate.created,[])
  assert.equal((await api('')).historyErrors,0)
  const all=await api('meeting/corrections')
  assert.equal(all.length,10)
  assert.deepEqual(all.slice(0,4),history)
  all.slice(4,6).forEach(item=>checkEditor(item,'this-computer',null,null))
  all.slice(6,8).forEach(item=>checkEditor(item,'environment-token',null,null))
  all.slice(8).forEach(item=>checkEditor(item,'key',{...user,name:'New name'},reason))
  for(const secret of [password,token,key,environmentToken,spoof.actor,spoof.actorId]) assert.ok(!JSON.stringify(all).includes(secret))
  assert.equal(all[2].operation,'detection-validity')
  assert.equal(all[8].operation,'add-laps')
  await api('users/'+user.id,'PATCH',{role:'seeder'})
  const capabilities=(await api('','GET',undefined,200,key)).capabilities
  for(const flag of ['discardedRaces','correctionHistory','correctionAttribution','guardedAppend','appendReceipts'])
    assert.equal(capabilities[flag],undefined)
  await api('meeting/corrections','GET',undefined,403,key)
  await api(detectionPath,'PATCH',{valid:false},403,key)
  history=all
  await api(root+'/reset','POST',{})
  assert.deepEqual(await api('meeting/corrections'),history)
})

await sandbox(async(api,eventId)=>{
  assert.equal(eventId,event)
  assert.deepEqual(await api('meeting/corrections'),history)
  const discarded=await api('meeting/discarded')
  assert.equal(discarded.length,1)
  assert.equal(discarded[0].race.id,raceId)
})
// Simulate pre-attribution files only in this disposable event after restart.
for(const item of history.slice(0,2)) {
  const path=join(data,'events',event,'Discarded','Corrections',item.snapshotId+'.json')
  const old=JSON.parse(readFileSync(path,'utf8'))
  for(const field of ['actor','actorId','authVia','reason','source']) {
    delete old[field]
    item[field]=null
  }
  writeFileSync(path,JSON.stringify(old))
}
await sandbox(async api=>assert.deepEqual(await api('meeting/corrections'),history))
const native=mkdtempSync(join(tmpdir(),'fpv-native-'))
let observed
await sandbox(async api=>{
  observed=await api('meeting/corrections')
  assert.equal(observed.length,4)
  for(const source of ['local','marshal']) {
    const pair=observed.filter(item=>item.source===source)
    assert.equal(pair.length,2)
    const before=pair.find(item=>item.phase==='before'),after=pair.find(item=>item.phase==='after')
    assert.equal(before.correctionId,after.correctionId)
    for(const item of pair) {
      assert.equal(item.operation,source==='local'?'manual-result':'marshal')
      for(const field of ['actor','actorId','authVia','reason']) assert.equal(item[field],null)
    }
    if(source==='local') assert.ok(after.race.results.some(r=>r.dnf && r.points===91))
    else assert.equal(after.race.laps.length,before.race.laps.length+1)
  }
},native,'--exercise-corrections')
await sandbox(async api=>assert.deepEqual(await api('meeting/corrections'),observed),native)
console.log('Verified REST, native and marshal edits, reset, restart and legacy evidence in',data,native)
