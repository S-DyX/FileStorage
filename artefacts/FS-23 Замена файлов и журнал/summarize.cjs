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
  if (!start || !done || !end || rows.some(r => Object.entries(r).some(([k,v])=>k !== 'phase' && !Number.isFinite(v))) ||
      start.connections <= 0 || done.ms <= 0 || done.temp || end.http_to_tcp !== done.http_to_tcp ||
      end.tcp_to_http !== done.tcp_to_http) throw Error('Invalid data in ' + name);
  if (start.phase !== 'start' || done.phase !== 'done' || end.phase !== 'end' ||
      rows.some(r => r.errors || r.json || r.client_pid !== start.client_pid ||
        r.server_pid !== start.server_pid || r.server_pid === r.client_pid ||
        r.connections !== (r.phase === 'end' ? 0 : start.connections)) ||
      end.temp || !end.post || !end.range || end.post !== end.binary ||
      end.post !== end.http_to_tcp || end.range !== end.tcp_to_http) throw Error('Run failed ' + name);
  function report(a,b) {
    const delta = k => b[k]-a[k];
    const ms = delta('ms'), posts = delta('http_to_tcp'), tcp = delta('tcp_to_http');
    const pairs = posts + tcp, large = delta('large_http_count');
    const avg = (k,n=posts) => delta(k)/1000/n;
    const out = {run:name.replace(/\.csv$/,''),from:a.ms/1000,to:b.ms/1000,pairs,pairs_s:1000*pairs/ms,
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
      read_ms:avg('read_file_us',probes),post_ms:delta('post_server_ms')/posts,
      queue_ms:avg('queue_us'),small_save_ms:avg('small_save_us',posts-large),
      stage_ms:avg('large_stage_us',large),publish_ms:avg('large_publish_us',large),
      sha_ms:avg('sha256_us'),tcp_write_ms:delta('tcp_write_ms')/tcp,
      range_ms:delta('http_read_ms')/tcp,tcp_read_ms:delta('tcp_read_ms')/posts});
    const moves = delta('moves')+delta('folder_moves');
    Object.assign(out, {
      server_gc_matched_pct:delta('server_matched_us')/10/ms,
      client_gc_matched_pct:delta('client_matched_us')/10/ms,
      server_kernel_ms_pair:delta('server_kernel_ms')/pairs,
      client_kernel_ms_pair:delta('client_kernel_ms')/pairs,
      moves, moves_pair:moves/pairs,
      storage_move_ms:(delta('move_total_us')+delta('folder_move_total_us'))/1000/moves,
      storage_move_ms_pair:(delta('move_total_us')+delta('folder_move_total_us'))/1000/pairs,
      deletes:delta('deletes')+delta('folder_deletes')
    });
    if (header) console.log(Object.keys(out).join(','));
    header = false;
    console.log(Object.values(out).map(v=>typeof v==='string'?v:Number.isFinite(v)?+v.toFixed(4):'').join(','));
  }
  report(start,done);
  const active = rows.filter(r=>r.phase === 'run');
  for (let i=0;i+3<active.length;i+=4) {
    // Drop the first 15 s after a switch for the alternating run.
    report(start.moves !== undefined && done.moves > 0 ? active[i] : i?active[i-1]:start,active[i+3]);
  }
}
