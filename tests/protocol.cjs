// Drive the real CLI against an isolated, loopback Responses fixture. No account or external model.
const fs=require('node:fs')
const http=require('node:http')
const {spawn,execFileSync}=require('node:child_process')
const path=require('node:path')
const {setTimeout:wait}=require('node:timers/promises')
const assert=require('node:assert/strict')
const root=path.resolve(__dirname,'..')
const tmp=fs.mkdtempSync(path.join(root,'.tmp-app-server-'))
const home=path.join(tmp,'deck')
const repo=path.join(tmp,'project')
let calls=0
const server=http.createServer(async(req,res)=>{
  const data=[]
  for await (const buf of req) data.push(buf)
  if(!req.url.endsWith('/responses')) {
    res.writeHead(404)
    return res.end()
  }
  const prompt=Buffer.concat(data).toString('utf8')
  const text=prompt.includes('分派给多名')?JSON.stringify({assignments:[{id:'web',task:'检查文件'}]}):
    prompt.includes('仅完成下列分工')?'协议测试完成':JSON.stringify({pass:true,findings:[],summary:'环境与事件测试'})
  const id='resp_'+(++calls)
  const item={type:'message',id:'msg_'+calls,role:'assistant',phase:'final_answer',
    content:[{type:'output_text',text,annotations:[]}]}
  res.writeHead(200,{'Content-Type':'text/event-stream'})
  const event=(type,value)=>res.write('event: '+type+'\ndata: '+JSON.stringify({type,...value})+'\n\n')
  event('response.created',{response:{id,status:'in_progress'}})
  event('response.output_item.added',{output_index:0,item:{...item,content:[]}})
  event('response.output_text.delta',{output_index:0,content_index:0,item_id:item.id,delta:text})
  event('response.output_item.done',{output_index:0,item})
  event('response.completed',{response:{id,status:'completed',output:[item],
    usage:{input_tokens:100,output_tokens:20,total_tokens:120,input_tokens_details:{cached_tokens:40}}}})
  res.end()
})

async function main(){
  await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
  const env={...process.env,CODEX_HOME:path.join(tmp,'codex'),HOME:tmp}
  for(const key of ['OPENAI_API_KEY','CODEX_API_KEY','OPENAI_BASE_URL','CODEX_THREAD_ID']) delete env[key]
  fs.mkdirSync(env.CODEX_HOME)
  fs.writeFileSync(path.join(env.CODEX_HOME,'config.toml'),[
    'model_provider = "fixture"', 'model = "fixture-local"','[model_providers.fixture]',
    'name = "Fixture"','base_url = "http://127.0.0.1:'+server.address().port+'/v1"',
    'wire_api = "responses"','requires_openai_auth = false', 'request_max_retries = 0', 'stream_max_retries = 0',
    '[windows]', 'sandbox = "unelevated"'
  ].join('\n'))
  fs.mkdirSync(repo)
  const git=(...args)=>execFileSync('git',args,{cwd:repo})
  git('init','-b','main')
  git('-c','user.name=Fixture','-c','user.email=test@example.invalid','commit','--allow-empty','-m','base')
  git('remote','add','origin',repo)
  const child=spawn(process.env.AGENT_DECK_TEST_EXE||path.join(root,'src/artifacts/win-x64/AgentProducer.exe'),['--headless',home],{env,cwd:tmp,windowsHide:true})
  try {
    for(let n=0;n<100&&!fs.existsSync(path.join(home,'endpoint.txt'));n++) await wait(100)
    const [url,key]=fs.readFileSync(path.join(home,'endpoint.txt'),'utf8').trim().split('#')
    async function api(route,data={}) {
      const response=await fetch(url+route,{method:'POST',body:JSON.stringify(data),headers:{'X-Deck':key}})
      const value=await response.json()
      assert.ok(response.ok,value.error)
      return value
    }
    let s=await api('state')
    for(let i=0;i<200 && s.env.checking;i++){await wait(200);s=await api('state')}
    assert.ok(s.env.ready,s.env.error)
    await api('config',{...s.team,spacing:0,timeout:1})
    await api('project',{repo})
    await api('start',{task:'离线协议检查'})
    for(let i=0;i<400;i++){
      await wait(200)
      s=await api('state')
      if(!s.busy)break
    }
    console.log('Local provider requests',calls,'stage',s.current.stage,'reported tokens',s.current.Tokens)
    assert.equal(s.current.status,'done',s.current.outcome)
    assert.equal(s.current.Tokens,600)
    assert.equal(s.current.steps[0].cached,40)
    const messages=async step=>(await api('replies',{id:s.current.id,step})).messages
    assert.deepEqual((await messages(2)).filter(m=>m.phase==='final_answer').map(m=>m.text),['协议测试完成'])
    assert.ok((await messages(1)).some(m=>m.text.includes('检查文件') && !m.text.includes('assignments')))
    assert.ok((await messages(4)).some(m=>m.text==='环境与事件测试'))
    assert.equal((await api('profile-usage')).total.tokens,600)
    assert.equal(calls,5)
    console.log('PASS real Codex CLI, loopback provider, usage, public replies and structured outputs')
  } finally {
    fs.writeFileSync(path.join(home,'stop'),'')
    if(child.exitCode===null) await new Promise(resolve=>child.once('exit',resolve))
  }
}
main().catch(e=>{console.error(e);process.exitCode=1}).finally(()=>server.close())
