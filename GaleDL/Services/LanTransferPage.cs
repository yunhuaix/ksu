namespace GaleDL.Services;

internal static class LanTransferPage
{
    public const string Html = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
<title>ksu · 局域网互传</title>
<style>
:root{--ink:#0f172a;--muted:#64748b;--line:#e4eaf1;--green:#0f9f83;--green2:#14b89a;--soft:#edfbf6;--bg:#f5f7fa}
*{box-sizing:border-box}
body{margin:0;background:linear-gradient(160deg,#f7fafc 0%,#eef6f4 100%);color:var(--ink);font-family:-apple-system,BlinkMacSystemFont,"Segoe UI","Microsoft YaHei",sans-serif;min-height:100vh}
.wrap{max-width:720px;margin:0 auto;padding:22px 16px 34px}
.top{display:flex;align-items:center;gap:12px;padding:8px 2px 20px}
.logo{width:42px;height:42px;border-radius:13px;background:linear-gradient(145deg,#0f9f83,#17c7a3);display:grid;place-items:center;color:white;font-weight:800;font-size:18px;box-shadow:0 8px 20px rgba(15,159,131,.22)}
.brand b{display:block;font-size:18px;letter-spacing:.2px}.brand span{display:block;color:var(--muted);font-size:12px;margin-top:3px}
.pill{margin-left:auto;background:var(--soft);border:1px solid #c9f0e4;color:#087f6b;border-radius:999px;padding:6px 10px;font-size:11px;white-space:nowrap}
.card{background:rgba(255,255,255,.94);border:1px solid var(--line);border-radius:20px;padding:20px;margin-bottom:14px;box-shadow:0 8px 28px rgba(15,23,42,.045)}
h1{font-size:21px;margin:0 0 7px;letter-spacing:-.3px}
h2{font-size:15px;margin:0 0 12px}
p{margin:0;color:var(--muted);font-size:13px;line-height:1.65}
.drop{margin-top:16px;border:1.5px dashed #b9dcd4;border-radius:16px;background:#f4fcfa;padding:26px 16px;text-align:center;cursor:pointer;transition:.18s;display:block}
.drop:active,.drop.over{background:#e9faf5;border-color:var(--green);transform:scale(.995)}
.drop .ico{width:48px;height:48px;margin:0 auto 8px;border-radius:15px;background:white;display:grid;place-items:center;color:var(--green);font-size:23px;box-shadow:0 4px 14px rgba(15,159,131,.12)}
.drop b{font-size:14px;display:block}.drop small{display:block;color:var(--muted);font-size:11.5px;margin-top:6px}
input[type=file]{display:none}
.queue{margin-top:12px;display:flex;flex-direction:column;gap:8px}
.urow{background:#f8fafc;border:1px solid #edf1f5;border-radius:12px;padding:10px 11px}
.uhead{display:flex;gap:8px;font-size:12px}.uname{font-weight:600;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;flex:1}.ustat{color:var(--muted);white-space:nowrap}
.bar{height:5px;background:#e8eef3;border-radius:99px;overflow:hidden;margin-top:8px}.bar i{display:block;height:100%;width:0;background:linear-gradient(90deg,var(--green),var(--green2));border-radius:99px;transition:width .18s}
.list{display:flex;flex-direction:column;gap:8px}
.file{display:flex;align-items:center;gap:10px;padding:11px 12px;background:#f8fafc;border:1px solid #edf1f5;border-radius:12px}
.fext{width:34px;height:34px;border-radius:9px;background:var(--soft);color:#087f6b;display:grid;place-items:center;font-size:10px;font-weight:800;flex:none}
.fmeta{min-width:0;flex:1}.fname{font-size:12.5px;font-weight:650;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}.fsize{font-size:11px;color:var(--muted);margin-top:3px}
.dl{color:#087f6b;text-decoration:none;background:white;border:1px solid #c9f0e4;border-radius:9px;padding:8px 10px;font-size:12px;font-weight:650;white-space:nowrap}
.empty{text-align:center;color:#94a3b8;font-size:12px;padding:14px 0 4px}
.note{font-size:11px;color:#94a3b8;line-height:1.7;text-align:center;padding:2px 12px}
.toast{position:fixed;left:50%;bottom:24px;transform:translateX(-50%) translateY(10px);background:#0f172a;color:white;padding:9px 14px;border-radius:10px;font-size:12px;opacity:0;pointer-events:none;transition:.2s;z-index:9}
.toast.show{opacity:1;transform:translateX(-50%) translateY(0)}
@media(max-width:480px){.wrap{padding:16px 12px 28px}.card{padding:17px;border-radius:17px}.pill{display:none}h1{font-size:19px}.top{padding-bottom:14px}}
</style>
</head>
<body>
<div class="wrap">
  <div class="top">
    <div class="logo">k</div>
    <div class="brand"><b>ksu 局域网互传</b><span>手机浏览器直接收发，不用装 App</span></div>
    <div class="pill">同一 Wi-Fi</div>
  </div>

  <section class="card">
    <h1>把文件传到电脑</h1>
    <p>选择文件，或直接拖到这里。文件只保存在这台电脑上，不经过云端。</p>
    <label class="drop" id="drop">
      <div class="ico">＋</div>
      <b>选择文件</b>
      <small>可多选 · 支持大文件</small>
      <input type="file" id="file" multiple>
    </label>
    <div class="queue" id="queue"></div>
  </section>

  <section class="card">
    <h2>电脑分享的文件</h2>
    <div class="list" id="files"><div class="empty">正在读取…</div></div>
  </section>

  <div class="note">仅在当前局域网内有效 · 链接含访问口令，请勿发到公网</div>
</div>
<div class="toast" id="toast"></div>

<script>
const token = new URLSearchParams(location.search).get('t') || '';
const $ = (id) => document.getElementById(id);
const queue = $('queue'), files = $('files'), drop = $('drop'), input = $('file');
let toastTimer = 0;

function toast(text) {
  const el = $('toast'); el.textContent = text; el.classList.add('show');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove('show'), 1800);
}
function esc(s) {
  return String(s).replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
}
function ext(name) {
  const i = name.lastIndexOf('.'); return i > 0 ? name.slice(i + 1, i + 5).toUpperCase() : 'FILE';
}
function sizeText(n) {
  if (!n) return '0 B';
  const u = ['B','KB','MB','GB']; let i = 0, v = n;
  while (v >= 1024 && i < u.length - 1) { v /= 1024; i++; }
  return v.toFixed(v >= 10 || i === 0 ? 0 : 1) + ' ' + u[i];
}
async function loadFiles() {
  try {
    const res = await fetch('api/state?t=' + encodeURIComponent(token), {cache:'no-store'});
    if (!res.ok) throw new Error('链接已失效，请重新扫码');
    const data = await res.json();
    if (!data.shared || !data.shared.length) {
      files.innerHTML = '<div class="empty">电脑还没有分享文件</div>';
      return;
    }
    files.innerHTML = data.shared.map(f => `
      <div class="file">
        <div class="fext">${esc(ext(f.name))}</div>
        <div class="fmeta"><div class="fname">${esc(f.name)}</div><div class="fsize">${esc(f.sizeText)}</div></div>
        <a class="dl" href="download/${encodeURIComponent(f.id)}?t=${encodeURIComponent(token)}">下载</a>
      </div>`).join('');
  } catch (e) {
    files.innerHTML = '<div class="empty">' + esc(e.message) + '</div>';
  }
}
function uploadOne(file) {
  const row = document.createElement('div');
  row.className = 'urow';
  row.innerHTML = `<div class="uhead"><div class="uname">${esc(file.name)}</div><div class="ustat">等待</div></div><div class="bar"><i></i></div>`;
  queue.appendChild(row);
  const bar = row.querySelector('.bar i'), stat = row.querySelector('.ustat');
  const xhr = new XMLHttpRequest();
  xhr.open('POST', 'api/upload?t=' + encodeURIComponent(token));
  xhr.upload.onprogress = e => {
    if (!e.lengthComputable) return;
    const p = Math.round(e.loaded / e.total * 100);
    bar.style.width = p + '%'; stat.textContent = p + '%';
  };
  xhr.onload = () => {
    let data = {};
    try { data = JSON.parse(xhr.responseText); } catch (_) {}
    if (xhr.status >= 200 && xhr.status < 300 && data.ok) {
      bar.style.width = '100%'; stat.textContent = '已完成'; row.style.borderColor = '#bfeade';
      toast('已发送到电脑');
    } else {
      stat.textContent = '失败'; row.style.borderColor = '#fecdd3';
      toast(data.error || '上传失败');
    }
  };
  xhr.onerror = () => { stat.textContent = '网络错误'; row.style.borderColor = '#fecdd3'; toast('上传中断'); };
  const fd = new FormData(); fd.append('file', file, file.name);
  stat.textContent = '上传中'; xhr.send(fd);
}
function uploadFiles(list) {
  const arr = Array.from(list || []).filter(f => f && f.size > 0);
  if (!arr.length) return;
  arr.forEach(uploadOne);
}
input.addEventListener('change', () => { uploadFiles(input.files); input.value = ''; });
drop.addEventListener('dragover', e => { e.preventDefault(); drop.classList.add('over'); });
drop.addEventListener('dragleave', () => drop.classList.remove('over'));
drop.addEventListener('drop', e => { e.preventDefault(); drop.classList.remove('over'); uploadFiles(e.dataTransfer.files); });
loadFiles();
setInterval(loadFiles, 5000);
</script>
</body>
</html>
""";
}
