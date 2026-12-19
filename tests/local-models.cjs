// Run against the headless build. The model and repository are isolated loopback fixtures.
const assert=require('node:assert/strict')
const fs=require('node:fs')
const path=require('node:path')
const http=require('node:http')
const {spawn,execFileSync}=require('node:child_process')
const {setTimeout:wait}=require('node:timers/promises')
const root=path.resolve(__dirname,'..')
const tmp=fs.mkdtempSync(path.join(process.env.AGENT_DECK_TEST_DIR||root,'.tmp-local-'))
const home=path.join(tmp,'profile'), repo=path.join(tmp,'project')
const exe=process.env.AGENT_DECK_TEST_EXE||path.join(root,'src/artifacts/win-x64/AgentProducer.exe')
const key='test-local-ephemeral'
const ids=['local-model:v1','local-model:dev']
const errors=[]
let expectedAuth, toolCalls=0
const service=http.createServer(async(req,res)=>{
  try {
    assert.equal(req.headers.authorization,expectedAuth)
    res.setHeader('Content-Type','application/json')
    const send=data=>res.end(JSON.stringify(data))
    if(req.method==='GET') {
      assert.ok(['/other/models','/v1/models'].includes(req.url))
      return send({data:[...ids,ids[0],'','x'.repeat(200)].map(id=>({id}))})
    }
    assert.equal(req.url,'/v1/chat/completions')
    const chunks=[]
    for await (const chunk of req) chunks.push(chunk)
    const body=JSON.parse(Buffer.concat(chunks))
    assert.equal(body.stream,false)
    let usage={prompt_tokens:120,completion_tokens:30,total_tokens:150,prompt_tokens_details:{cached_tokens:20}}
    const message={role:'assistant',content:'OK'}
    if (!body.tools) {
      assert.deepEqual(body.messages,[{role:'user',content:'Reply with OK only.'}])
      if(body.model==='blank') message.content=''
      if(body.model==='unreported') usage=undefined
    } else {
      const finish=body.tools.find(t=>t.function.name==='submit_result')
      const call=(name,args)=>{
        message.content=null
        // Compatible model servers may emit an arguments object without a call id.
        message.tool_calls=[{type:'function',function:{name,arguments:args}}]
      }
      if(finish) {
        assert.equal(body.model,ids[0])
        const plan=!!finish.function.parameters.properties.assignments
        call('submit_result',plan?{assignments:[{id:'web',task:'只读检查'}]}:{pass:true,findings:[],summary:'fixture'})
      } else {
        assert.equal(body.model,ids[1])
        const result=body.messages.find(m=>m.role==='tool')
        if(!result) {
          const tools=body.tools.map(t=>t.function.name)
          if(tools.includes('update_plan')) call('update_plan',{plan:[{step:'Verify input',status:'completed'}]})
          else {
            assert.ok(tools.includes('exec_command'))
            call('exec_command',{cmd:'Get-Location'})
          }
        } else {
          const assistant=body.messages.find(m=>m.tool_calls)
          assert.equal(result.tool_call_id,assistant.tool_calls[0].id)
          assert.ok(result.tool_call_id)
          assert.equal(typeof assistant.tool_calls[0].function.arguments,'string')
          toolCalls++
          usage=undefined
        }
      }
    }
    send({choices:[{message}],usage})
  } catch(error) {
    errors.push(error)
    res.writeHead(400)
    res.end()
  }
})

async function run() {
  await new Promise(resolve=>service.listen(0,'127.0.0.1',resolve))
  const base='http://127.0.0.1:'+service.address().port
  const env={...process.env,CODEX_HOME:path.join(tmp,'codex'),HOME:tmp}
  for (const name of ['OPENAI_API_KEY','OPENAI_BASE_URL','CODEX_API_KEY','CODEX_THREAD_ID']) delete env[name]
  fs.mkdirSync(env.CODEX_HOME)
  fs.writeFileSync(path.join(env.CODEX_HOME,'config.toml'),[
    'model_provider = "fixture"', 'model = "test-default"', '[model_providers.fixture]',
    'name = "Local fixture"', 'base_url = "'+base+'/unused"', 'requires_openai_auth = false',
    'wire_api = "responses"', '[windows]', 'sandbox = "unelevated"'
  ].join('\n'))
  fs.mkdirSync(repo)
  const git=(...args)=>execFileSync('git',args,{cwd:repo})
  git('init','-b','main')
  git('-c','user.name=Fixture','-c','user.email=fixture@example.invalid','commit','--allow-empty','-m','base')
  const app=spawn(exe,['--headless',home],{env,cwd:tmp,windowsHide:true,stdio:'ignore'})
  try {
    const endpoint=path.join(home,'endpoint.txt')
    for(let i=0;i<100&&!fs.existsSync(endpoint);i++) await wait(100)
    const [url,secret]=fs.readFileSync(endpoint,'utf8').trim().split('#')
    async function api(route,body={},status=200) {
      const res=await fetch(url+route,{method:'POST',headers:{'X-Deck':secret},body:JSON.stringify(body)})
      const result=await res.json()
      assert.ok(!JSON.stringify(result).includes(key))
      assert.equal(res.status,status,JSON.stringify(result))
      return result
    }
    const local={id:'local',address:base+'/v1',model:ids[0]}
    const settings=async()=> (await api('state')).providers.find(p=>p.id==='local')
    assert.equal((await settings()).configured,false)
    for (const address of ['https://invalid.example/v1',base+'/v1/models',base+'?a=b',base+'/v1/chat/completions']) {
      await api('provider',{...local,address},400)
    }
    assert.deepEqual((await api('list-models',local)).models,ids)
    await api('provider',{...local,key})
    assert.ok(!fs.readFileSync(path.join(home,'provider-local.json'),'utf8').includes(key))
    expectedAuth='Bearer '+key
    assert.deepEqual((await api('list-models',local)).models,ids)
    expectedAuth=undefined
    await api('list-models',{...local,address:base+'/other'})
    await api('provider',{...local,clearKey:true})
    assert.equal((await settings()).hasKey,false)
    assert.equal((await settings()).configured,true)
    const test=await api('test-provider',local)
    assert.equal(test.usage.totalTokens,150)
    assert.equal(test.usage.cachedInputTokens,20)
    await api('test-provider',{...local,model:'blank'},400)
    assert.equal((await api('test-provider',{...local,model:'unreported'})).usage,null)
    let s=await api('state')
    assert.equal(s.usage.all.total.tokens,300)
    assert.equal(s.usage.all.total.missing,1)
    assert.deepEqual(errors,[])
    console.log('PASS model discovery, loopback restriction, optional keys, endpoint isolation, test metering')
    if(process.argv.includes('--connection-only')) return
    for(let i=0;i<200&&s.env.checking;i++) {await wait(200);s=await api('state')}
    assert.ok(s.env.sandbox,s.env.error)
    for(const a of [...s.team.agents,s.team.initializer]) {
      a.provider='local'
      if(a.id==='web') a.model=ids[1]
    }
    await api('config',{...s.team,spacing:0,timeout:1})
    await api('project',{repo})
    await api('start',{task:'Local fixture'})
    for(let i=0;i<450;i++) {
      await wait(200)
      s=await api('state')
      if(!s.busy) break
    }
    assert.deepEqual(errors,[])
    assert.equal(s.current.status,'done',s.current.outcome)
    assert.equal(s.current.steps.length,6)
    assert.equal(s.current.Tokens,750)
    assert.equal(toolCalls,1)
    assert.equal(s.current.steps.find(step=>step.id==='web').partial,true)
    assert.equal(s.usage.all.total.tokens,1050)
    assert.equal(s.usage.all.total.missing,2)
    assert.equal(s.usage.project.total.tokens,750)
    assert.equal(s.usage.project.total.cached,100)
    assert.equal(git('remote').toString().trim(),'')
    await api('forget-provider',{id:'local'})
    assert.equal((await settings()).configured,false)
    await api('start',{task:'must fail'},400)
    console.log('PASS real CLI, local Git, all-local team, model override, tool call, partial usage, no double counting')
  } finally {
    if(fs.existsSync(home))fs.writeFileSync(path.join(home,'stop'),'')
    if(app.exitCode===null) await new Promise(resolve=>app.once('exit',resolve))
  }
}
run().catch(error=>{console.error(error,...errors);process.exitCode=1}).finally(()=>{
  service.close()
  service.closeAllConnections()
})
