const assert=require('node:assert/strict')
const http=require('node:http')
const fs=require('node:fs')
const path=require('node:path')
const {spawn,execFileSync}=require('node:child_process')
const {setTimeout:wait}=require('node:timers/promises')
const root=path.resolve(__dirname,'../..')
const tmp=fs.mkdtempSync(path.join(root,'.tmp-deck-providers-'))
const home=path.join(tmp,'home'), repo=path.join(tmp,'repo')
const prepared=process.env.AGENT_DECK_PREPARED_PROFILE
const ids=['claude','deepseek','glm','kimi','gemini']
const secret=id=>'fixture-key-'+id
const seen=[]
const errors=[]
let toolReturn=false
const server=http.createServer(async(req,res)=>{
  try {
    const [,id]=req.url.split('/')
    const claude=id==='claude'
    const data=[]
    for await (const part of req)data.push(part)
    const body=JSON.parse(Buffer.concat(data))
    assert.ok(ids.includes(id),req.url)
    assert.equal(req.url,'/'+id+(claude?'/messages':'/chat/completions'))
    assert.equal(claude?req.headers['x-api-key']:req.headers.authorization,(claude?'':'Bearer ')+secret(id))
    if(claude)assert.equal(req.headers['anthropic-version'],'2023-06-01')
    if(body.model==='denied'){
      res.writeHead(401)
      return res.end(JSON.stringify({error:{message:secret(id)}}))
    }
    const test=!body.tools
    seen.push(id+':'+(test?'test':body.model))
    assert.equal(body.model,(!test&&id==='kimi'?'override-':'fixture-')+id)
    if(test)assert.deepEqual(body.messages,[{role:'user',content:'Reply with OK only.'}])
    const prompt=JSON.stringify(body.messages)
    const plan=prompt.includes('分派给多名')
    const tools=(body.tools||[]).map(t=>claude?t.name:t.function.name)
    let call, args
    if(!test && tools.includes('submit_result')) {
      call='submit_result'
      args=plan?{assignments:[{id:'web',task:'前端'},{id:'api',task:'后端'}]}:{pass:true,summary:'检查完成'}
    }
    if(!test && id==='kimi') {
      const result=body.messages.find(m=>m.role==='tool')
      if(!result) {
        assert.ok(tools.includes('exec_command'))
        call='exec_command'
        args=prepared ? {yield_time_ms:30000,cmd:[
          'dotnet --version', 'pnpm.cmd --version', './frontend/node_modules/.bin/vitest.cmd --version',
          'dotnet restore tests/backend/Travis.UnitTests/Travis.UnitTests.csproj --configfile tests/NuGet.Config --disable-build-servers --verbosity quiet',
          'if ($LASTEXITCODE -eq 0 -and (Test-Path tests/backend/Travis.UnitTests/obj/project.assets.json)) {Write-Output "ASSETS_READY"}'
        ].join('; ')} : {cmd:'Get-Location'}
      } else {
        assert.equal(result.tool_call_id,'tool-kimi')
        assert.equal(body.messages.find(m=>m.tool_calls)?.reasoning_content,'test-signature')
        assert.ok(result.content.length>0)
        if(prepared){
          console.log('Sandbox tools',result.content.slice(0,500))
          assert.match(result.content,/10\.0\.\d+/)
          assert.match(result.content,/10\.34\.5/)
          assert.match(result.content,/vitest\//)
          assert.match(result.content,/ASSETS_READY/)
        }
        toolReturn=true
      }
    }
    res.setHeader('Content-Type','application/json')
    const content=call ? [{type:'tool_use',id:'tool-'+id,name:call,input:args}] : [{type:'text',text:'OK'}]
    const message={role:'assistant',content:call?null:'OK'}
    if(call) {
      message.reasoning_content='test-signature'
      message.tool_calls=[{id:'tool-'+id,type:'function',function:{name:call,arguments:JSON.stringify(args)}}]
    }
    res.end(JSON.stringify(claude?{content,usage:{input_tokens:75,cache_read_input_tokens:25,output_tokens:20}}:
      {choices:[{message}],usage:{prompt_tokens:100,completion_tokens:20,total_tokens:120,prompt_tokens_details:{cached_tokens:25}}}))
  } catch(e) {
    errors.push(e)
    res.writeHead(400)
    res.end()
  }
})

async function main(){
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
  const base='http://127.0.0.1:'+server.address().port
  const env={...process.env,CODEX_HOME:path.join(tmp,'codex'),HOME:tmp}
  for(const key of ['OPENAI_API_KEY','CODEX_API_KEY','OPENAI_BASE_URL','CODEX_THREAD_ID']) delete env[key]
  fs.mkdirSync(env.CODEX_HOME)
  fs.writeFileSync(path.join(env.CODEX_HOME,'config.toml'),[
    'model_provider = "fixture"', 'model = "fixture-local"','[model_providers.fixture]',
    'name = "Fixture"','base_url = "'+base+'/unwanted"','wire_api = "responses"','requires_openai_auth = false',
    '[windows]', 'sandbox = "unelevated"'
  ].join('\n'))
  const git=(...args)=>execFileSync('git',args,{cwd:repo})
  if(prepared){
    // Optional Windows acceptance on this repository. Only the receipt is copied.
    const hash=p=>require('node:crypto').createHash('sha256').update(p.toUpperCase()).digest('hex').toUpperCase().slice(0,16)
    const source=JSON.parse(fs.readFileSync(path.join(prepared,'project.json'),'utf8')).repo
    const file=path.join(prepared,'env',hash(source),'state.json')
    const receipt=JSON.parse(fs.readFileSync(file,'utf8'))
    assert.equal(receipt.status,'ready')
    execFileSync('git',['clone','-q','--shared','--no-checkout',root,repo])
    git('checkout','-q','-B','main',receipt.revision)
    git('remote','remove','origin')
    const target=path.join(home,'env',hash(repo))
    fs.mkdirSync(target,{recursive:true})
    fs.copyFileSync(file,path.join(target,'state.json'))
  }else{
    fs.mkdirSync(repo)
    git('init','-b','main')
    git('-c','user.name=Fixture','-c','user.email=test@example.invalid','commit','--allow-empty','-m','base')
  }
  git('remote','add','origin',repo)
  const app=spawn(process.env.AGENT_DECK_TEST_EXE||path.join(root,'tools/agent-console/artifacts/win-x64/AgentDeck.exe'),['--headless',home],{env,cwd:tmp,windowsHide:true,stdio:'ignore'})
  try {
    for(let n=0;n<100&&!fs.existsSync(path.join(home,'endpoint.txt'));n++) await wait(100)
    const [url,key]=fs.readFileSync(path.join(home,'endpoint.txt'),'utf8').trim().split('#')
    async function api(route,data={},code=200) {
      const response=await fetch(url+route,{method:'POST',body:JSON.stringify(data),headers:{'X-Deck':key}})
      const value=await response.json()
      assert.ok(!JSON.stringify(value).includes('fixture-key-'))
      assert.equal(response.status,code,JSON.stringify(value))
      return value
    }
    let s=await api('state')
    for(let i=0;i<150&&s.env.checking;i++){await wait(200);s=await api('state')}
    assert.ok(s.env.ready,s.env.error)
    assert.deepEqual(s.providers.map(p=>p.id),ids)
    await api('project',{repo})
    const assigned={lead:'deepseek',env:'claude',web:'kimi',api:'gemini',review:'glm'}
    for(const a of s.team.agents){
      if(!assigned[a.id])a.enabled=false
      else a.provider=assigned[a.id]
      if(a.id==='web')a.model='override-kimi'
    }
    await api('config',{...s.team,spacing:0,timeout:1})
    await api('start',{task:'No key'},400)
    for(const id of ids) {
      const payload={id,address:base+'/'+id,model:'fixture-'+id,key:secret(id)}
      await api('provider',{...payload,address:'http://example.org/v1'},400)
      await api('provider',payload)
      assert.ok(!fs.readFileSync(path.join(home,'provider-'+id+'.json'),'utf8').includes(secret(id)))
      delete payload.key
      await api('provider',{...payload,address:base+'/other'},400)
      assert.ok((await api('test-provider',payload)).ok)
      await api('test-provider',{...payload,model:'denied'},400)
    }
    assert.equal(seen.length,5)
    console.log('PASS five connection tests, endpoint binding, credential isolation and sanitized errors')
    await api('start',{task:'混合服务商离线协议验收'})
    for(let i=0;i<400;i++){
      await wait(200)
      s=await api('state')
      if(!s.busy) break
    }
    console.log(seen, s.current.stage, s.current.Tokens)
    assert.deepEqual(errors,[])
    assert.equal(s.current.status,'done',s.current.outcome)
    assert.equal(s.current.steps.length,6)
    assert.ok(toolReturn)
    assert.equal(s.current.Tokens,prepared?720:840)
    assert.equal(s.current.steps[0].cached,prepared?0:25)
    if(prepared) assert.equal(s.current.steps[0].tokens,0)
    assert.equal(s.current.steps.find(x=>x.id==='web').tokens,240)
    for(const id of ids.filter(id=>!prepared||id!=='claude')) assert.ok(seen.some(x=>x.endsWith('-'+id)))
    await api('forget-provider',{id:'glm'})
    await api('start',{task:'missing key'},400)
    console.log('PASS real CLI, mixed team, structured output, tool result round trip, usage, key removal')
  } finally {
    fs.writeFileSync(path.join(home,'stop'),'')
    if(app.exitCode===null)await new Promise(resolve=>app.once('exit',resolve))
  }
}
main().catch(err=>{console.error(err,...errors);process.exitCode=1}).finally(()=>{server.close();server.closeAllConnections()})
