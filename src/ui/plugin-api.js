'use strict'
// Inside the opaque-origin plugin frame. This one-use channel is the only
// connection to the host. Neither the authenticated API key nor a path crosses it.
;(() => {
  let serial=0
  const waiting=new Map()
  const connection=new Promise(resolve=>{
    function receive(e){
      if(e.source!==parent || e.data!=='ap:connect' || e.ports.length!==1) return
      window.removeEventListener('message',receive)
      const port=e.ports[0]
      port.onmessage=({data})=>{
        const call=waiting.get(data.id)
        if(!call) return
        waiting.delete(data.id)
        if(data.error) call.reject(new Error(data.error))
        else call.resolve(data.value)
      }
      resolve(port)
    }
    window.addEventListener('message',receive)
  })
  const call=async (method,data={})=>{
    const port=await connection
    return new Promise((resolve,reject)=>{
      const id=++serial
      waiting.set(id,{resolve,reject})
      try { port.postMessage({id,method,data}) }
      catch(err){waiting.delete(id);reject(err)}
    })
  }
  window.AP=Object.freeze({
    context:()=>call('context'),load:()=>call('load'),save:value=>call('save',{value}),
    task:request=>call('task',request),runs:()=>call('runs'),board:()=>call('board'),
    check:name=>call('check',{name}),copy:text=>call('copy',{text}),
    confirm:text=>call('confirm',{text}),download:id=>call('download',{id}),extract:id=>call('extract',{id}),
    attach:file=>call('attach',{file})
  })
})()
