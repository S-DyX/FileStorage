const fs = require('node:fs');
const names = process.argv.slice(2);
if (!names.length) throw Error('Pass CSV paths');
let header = true;
for (const name of names) {
  const [columns, ...lines] = fs.readFileSync(name,'utf8').trim().split(/\r?\n/);
  const keys = columns.split(',');
  const rows = lines.map(line => {
    const values = line.split(',');
    if (values.length !== keys.length) throw Error('Truncated row');
    return Object.fromEntries(keys.map((k,i)=>[k,i ? Number(values[i]) : values[i]]));
  });
  const start = rows[0], done = rows.at(-2), end = rows.at(-1);
  const blocks = end?.post === end?.http_to_tcp ? 1 : 3;
  if (!start || !done || !end || rows.some(r => Object.entries(r).some(([k,v])=>k !== 'phase' && !Number.isFinite(v))) ||
      start.connections <= 0 || done.ms <= 0 || done.temp || end.http_to_tcp !== done.http_to_tcp ||
      end.tcp_to_http !== done.tcp_to_http) throw Error('Invalid data in ' + name);
  if (start.phase !== 'start' || done.phase !== 'done' || end.phase !== 'end' ||
      rows.some(r => r.errors || r.json || r.client_pid !== start.client_pid ||
        r.server_pid !== start.server_pid || r.server_pid === r.client_pid ||
        r.connections !== (r.phase === 'end' ? 0 : start.connections)) ||
      end.temp || !end.post || !end.range || end.post !== end.binary ||
      end.post !== blocks*end.http_to_tcp || end.range !== end.tcp_to_http) throw Error('Run failed ' + name);
  if (!done.file_move_count || done.file_move_count !== done.index_update_count ||
      done.file_move_count !== done.journal_write_count || (!done.moves && done.file_move_count !== done.http_to_tcp + done.tcp_to_http))
    throw Error('Expected one move, index update and journal event per changed file in ' + name);
  function report(a,b) {
    const delta = k => b[k]-a[k];
    const ms = delta('ms'), posts = delta('http_to_tcp'), tcp = delta('tcp_to_http');
    const pairs = posts + tcp, large = delta('large_http_count');
    const avg = (k,n=posts) => delta(k)/1000/n;
    const out = {run:name.replace(/\.csv$/,''),blocks,from:a.ms/1000,to:b.ms/1000,pairs,pairs_s:1000*pairs/ms,
      busy_pct:100*(1-delta('idle')/delta('total'))};
    for (const role of ['server','client']) {
      const d = k => delta(role+'_'+k);
      Object.assign(out, {
        [role+'_cores']:d('cpu_ms')/ms, [role+'_cpu_ms_pair']:d('cpu_ms')/pairs,
        [role+'_cycles_pair']:d('cycles')/pairs, [role+'_pause_pct']:d('pause_us')/10/ms,
        [role+'_bytes_pair']:d('alloc')/pairs
      });
    }
    const probes = delta('probe_count');
    Object.assign(out,{write_ms:avg('write_us',probes),move_ms:avg('move_us',probes),
      read_ms:avg('read_file_us',probes),http_upload_ms:delta('http_write_ms')/posts,post_ms:delta('post_server_ms')/(posts*blocks),
      tcp_write_ms:delta('tcp_write_ms')/tcp,
      range_ms:delta('http_read_ms')/tcp,tcp_read_ms:delta('tcp_read_ms')/posts});
    out.group_records = delta('group_records') || 0;
    out.group_flushes = delta('group_flush_count') || 0;
    out.metadata_flushes = delta('checkpoint_count') - out.group_records + out.group_flushes;
    out.handle_moves = delta('handle_moves');
    out.rename_retries = delta('rename_retries');
    out.server_kernel_ms_pair = delta('server_kernel_ms')/pairs;
    for (const stage of ['file_move','index_update','journal_write','journal_batch','block_copy','block_write','block_flush','checkpoint']) {
      const n = delta(stage+'_count');
      out[stage+'_count'] = n;
      out[stage+'_mean_us'] = n ? delta(stage+'_us')/n : null;
    }
    out.wait_ms = (delta("block_flush_wait_us") || 0)/1000/delta("block_copy_count");
    out.data_ms_per_block = out.wait_ms + (delta("block_copy_us")+delta("block_flush_us"))/1000/delta("block_copy_count");
    out.final_overlap = delta('final_commit_count') || 0;
    out.final_ms = delta('final_commit_us') / out.final_overlap / 1000;
    out.direct_writes = delta("direct_write_count") || 0;
    out.writes_per_block = (delta("block_write_count")+out.direct_writes)/delta("block_copy_count");
    if (header) console.log(Object.keys(out).join(','));
    header = false;
    console.log(Object.values(out).map(v=>typeof v==='string'?v:Number.isFinite(v)?+v.toFixed(4):'').join(','));
  }
  if (done.block_flush_count !== done.post || done.checkpoint_count !== done.post ||
      done.block_copy_count !== done.post) throw Error('Missing block measurements in ' + name);
  report(start,done);
  const active = rows.filter(r=>r.phase === 'run');
  for (let i=0;i<active.length;i++) report(i ? active[i-1] : start,active[i]);
  for (let i=0;i+3<active.length;i+=4) {
    report(done.moves ? active[i] : i?active[i-1]:start,active[i+3]);
  }
}
