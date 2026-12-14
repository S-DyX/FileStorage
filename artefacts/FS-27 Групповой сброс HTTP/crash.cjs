const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const {spawn} = require('node:child_process');
const {once} = require('node:events');
const {createHash} = require('node:crypto');
const {createInterface} = require('node:readline');
const hash = data => createHash('sha256').update(data).digest('hex').toUpperCase();
const prefix = Buffer.alloc(1048576, 25), tail = Buffer.alloc(65537, 27);
async function run(root, crash, work) {
  const child = spawn('dotnet', ['bin/Release/net6.0/Mixed.dll','--server'], {
    env:{...process.env,FS27_TEST_ROOT:root,FS27_CRASH:crash,FILESTORAGE_HttpUploadGroupCommit:'true'},
    stdio:['pipe','pipe','inherit'],windowsHide:true
  });
  const exit = once(child, 'exit');
  const lines = createInterface({input:child.stdout});
  let stopped = '';
  lines.on('line', line => {if(line.startsWith('CRASH ')) stopped = line.slice(6);});
  const timer = setTimeout(()=>child.kill(),30000);
  try {
    const [first] = await Promise.race([once(lines,'line'),exit.then(()=>{throw Error('Startup failed')})]);
    const api = first.split(' ')[0] + '/api/v1/filestorage/';
    async function send(final,key='a') {
      const id = key.repeat(40), session = key.repeat(64);
      const body = final ? tail : prefix;
      const query = new URLSearchParams({id,session,offset:final?prefix.length:0,final,
        sha256:hash(body),previous:final?hash(hash(prefix)):''});
      const result = await fetch(api+'upload-block?'+query,{method:'POST',body,
        headers:{'Content-Type':'application/octet-stream'},signal:AbortSignal.timeout(15000)});
      assert.equal(result.status,200);
      return result.json();
    }
    await work(send,api);
    child.stdin.end();
    const [code] = await exit;
    if(crash) {assert.equal(stopped,crash);assert.notEqual(code,0);}
    else assert.equal(code,0);
  } finally {clearTimeout(timer); if(child.exitCode === null) child.kill();await exit;}
}
(async()=>{
  console.log('phase,sessions,result');
  for(const phase of ['block_flush','group_flush','file_move']) {
    const root=fs.mkdtempSync(path.resolve('obj','fs27-'));
    try {
      const keys = phase === 'group_flush' ? [...'abcdef12'] : ['a'];
      await run(root,'',async send=>Promise.all(keys.map(async key=>{
        assert.equal((await send(false,key)).offset,prefix.length);
      })));
      await run(root,phase,async send=>Promise.all(keys.map(key=>assert.rejects(send(true,key),TypeError))));
      await run(root,'',async (send,api)=>{
        for(const key of keys) {
          const replay=await send(false,key);
          assert.equal(replay.complete,phase==='file_move');
          assert.equal(replay.offset,prefix.length+(replay.complete?tail.length:0));
          assert.equal((await send(true,key)).complete,true);
          const file=await fetch(api+'stream?id='+key.repeat(40));
          assert.equal(file.status,200);
          assert.deepEqual(Buffer.from(await file.arrayBuffer()),Buffer.concat([prefix,tail]));
        }
      });
      await run(root,'',async send=>Promise.all(keys.map(async key=>{
        assert.equal((await send(true,key)).complete,true);
      })));
      assert.ok(!fs.readdirSync(path.join(root,'.fs-http-v1')).some(f=>/\.(part|tmp|new)$/.test(f)));
      console.log(phase+','+keys.length+',ok');
    } finally {fs.rmSync(root,{recursive:true,force:true});}
  }
})().catch(error=>{console.error(error.message.slice(0,400));process.exitCode=1;});
