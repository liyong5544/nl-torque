'use strict';
const $=selector=>document.querySelector(selector);
const form=$('#issue-form');
let keyStatus=null,token='',records=[],requestId=null,replacesLicenseId=null,completed=false,sending=false,lastLicenseId=null;
function message(text,success=false){$('#global-message').textContent=text;$('#global-message').classList.toggle('success',success);}
function updateSubmit(){
 $('#issue-button').disabled=sending||!keyStatus?.unlocked||completed;
 $('#issue-button').textContent=sending?'正在签名并保存…':completed?'本次授权已签发':'签发并下载许可证';
}
async function loadStatus(){
 const response=await fetch('/api/status',{cache:'no-store'});
 if(!response.ok)throw Error('本机签发服务未连接。');
 keyStatus=await response.json();token=keyStatus.token;
 $('#key-id').textContent=keyStatus.keyId;
 $('#key-status').textContent=keyStatus.unlocked?'签名私钥已解锁':'签名私钥已锁定';
 $('#key-dot').classList.toggle('ready',keyStatus.unlocked);
 $('#key-action').textContent=keyStatus.unlocked?'锁定私钥':'解锁私钥';$('#key-action').disabled=false;
 $('#records-path').textContent='CSV 记录保存位置　'+keyStatus.recordsPath;
 updateSubmit();
}
async function api(path,options={},retry=true){
 const response=await fetch(path,{...options,cache:'no-store',headers:{'X-Authority-Token':token,...options.headers}});
 if(response.status===403&&retry){await loadStatus();return api(path,options,false);}
 if(!response.ok){let error;try{error=(await response.json()).error;}catch{}throw Error(error||'请求失败，请刷新后重试。');}
 return response;
}
function showPage(name){
 $('#issue-page').hidden=name!=='issue';$('#records-page').hidden=name!=='records';
 $('#page-title').textContent=name==='issue'?'签发授权':'签发记录';
 document.querySelectorAll('.nav').forEach(button=>{const active=button.dataset.page===name;button.classList.toggle('active',active);if(active)button.setAttribute('aria-current','page');else button.removeAttribute('aria-current');});
 if(name==='records')void loadRecords();
}
document.querySelectorAll('.nav').forEach(button=>button.onclick=()=>showPage(button.dataset.page));
function date(value){return value?new Date(value).toLocaleString('zh-CN',{hour12:false}):'永久授权';}
function renderRecords(){
 const query=$('#record-search').value.trim().toLowerCase();
 const filtered=records.filter(record=>[record.customerName,record.machineId,record.licenseId,record.replacesLicenseId].some(value=>value&&value.toLowerCase().includes(query)));
 const body=$('#records-body');body.replaceChildren();
 for(const record of filtered){
  const row=document.createElement('tr');
  const customer=document.createElement('td');customer.append(document.createTextNode(record.customerName));
  const id=document.createElement('small');id.className='mono';id.textContent=record.licenseId;customer.append(id);
  if(record.replacesLicenseId){const origin=document.createElement('small');origin.textContent='换卡来源　'+record.replacesLicenseId;customer.append(origin);}
  const machine=document.createElement('td');const code=document.createElement('span');code.className='mono';code.textContent=record.machineId;machine.append(code);
  const expiry=document.createElement('td');expiry.textContent=date(record.expiresAt);
  const issued=document.createElement('td');issued.textContent=date(record.issuedAt);
  const actions=document.createElement('td');
  const download=document.createElement('button');download.className='text-button';download.textContent='下载 .lic';download.onclick=()=>downloadLicense(record.licenseId).catch(error=>message(error.message));
  const reissue=document.createElement('button');reissue.className='text-button';reissue.textContent='换卡重签';reissue.onclick=()=>prepareReissue(record);
  actions.append(download,reissue);row.append(customer,machine,expiry,issued,actions);body.append(row);
 }
 $('#records-empty').hidden=filtered.length>0;
 $('#records-empty').textContent=query?'未找到匹配记录。':'还没有签发记录。';
}
async function loadRecords(){
 try{records=await (await api('/api/licenses')).json();renderRecords();}
 catch(error){message(error.message);$('#records-empty').textContent='记录读取失败，请点击刷新重试。';}
}
$('#record-search').oninput=renderRecords;
$('#refresh-records').onclick=()=>loadStatus().then(loadRecords).catch(error=>message(error.message));
async function download(path,filename){
 const response=await api(path);const url=URL.createObjectURL(await response.blob());
 const anchor=document.createElement('a');anchor.href=url;anchor.download=filename;document.body.append(anchor);anchor.click();anchor.remove();setTimeout(()=>URL.revokeObjectURL(url),30000);
}
async function downloadLicense(id){return download('/api/licenses/'+encodeURIComponent(id)+'/download',id+'.lic');}
$('#export-csv').onclick=()=>download('/api/records.csv','issuance.csv').catch(error=>message(error.message));
$('#download-result').onclick=()=>lastLicenseId&&downloadLicense(lastLicenseId).catch(error=>message(error.message));
function dirty(){if(sending)return;completed=false;requestId=null;updateSubmit();}
form.addEventListener('input',dirty);
function resetForm(){
 form.reset();replacesLicenseId=null;requestId=null;completed=false;
 $('#reissue-badge').hidden=true;$('#reissue-info').hidden=true;message('');updateSubmit();
}
$('#clear-form').onclick=resetForm;
function prepareReissue(record){
 resetForm();replacesLicenseId=record.licenseId;$('#customer').value=record.customerName;$('#machine').value='';
 if(!record.expiresAt)$('#duration').value='permanent';
 if(record.expiresAt){
  const days=Math.round((new Date(record.expiresAt)-new Date(record.issuedAt))/86400000);
  $('#duration').value=['7','30','365'].includes(String(days))?String(days):'7';
 }
 $('#reissue-badge').hidden=false;$('#reissue-info').hidden=false;
 $('#reissue-info').textContent='原授权 '+record.licenseId+'。请填写新采集卡的机器码，并确认授权期限。原离线许可证仍按原期限有效。';
 showPage('issue');$('#machine').focus();window.scrollTo({top:0,behavior:'smooth'});
}
form.onsubmit=async event=>{
 event.preventDefault();if(sending||completed)return;
 const machine=$('#machine').value.trim().toUpperCase();
 if(!/^TQ-(?:[0-9A-F]{4}-){7}[0-9A-F]{4}$/.test(machine)){message('请填写完整的 128 位机器码。');$('#machine').focus();return;}
 requestId=requestId||crypto.randomUUID();
 const request={requestId,customerName:$('#customer').value.trim(),machineId:machine,durationDays:$('#duration').value==='permanent'?null:Number($('#duration').value),replacesLicenseId};
 sending=true;message('');form.querySelectorAll('input,select,button').forEach(input=>input.disabled=true);updateSubmit();
 try{
  const result=await (await api('/api/licenses',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(request)})).json();
  lastLicenseId=result.licenseId;completed=true;requestId=null;
  $('#empty-result').hidden=true;$('#issue-result').hidden=false;
  $('#result-customer').textContent=result.customerName;$('#result-id').textContent=result.licenseId;$('#result-expiry').textContent=date(result.expiresAt);
  message('许可证已签发，CSV 记录已保存。',true);void loadRecords();
  try{await downloadLicense(result.licenseId);}catch(error){message('许可证已归档，下载失败。请点击右侧下载按钮或从签发记录重新导出。');}
 }catch(error){message(error.message);}
 finally{sending=false;form.querySelectorAll('input,select,button').forEach(input=>input.disabled=false);updateSubmit();}
};
$('#key-action').onclick=async()=>{
 if(keyStatus?.unlocked){try{await api('/api/lock',{method:'POST'});await loadStatus();}catch(error){message(error.message);}}
 else{$('#unlock-message').textContent='';$('#unlock-dialog').showModal();$('#password').focus();}
};
$('#close-unlock').onclick=()=>$('#unlock-dialog').close();
$('#unlock-dialog').onclose=()=>{$('#password').value='';$('#password-file').value='';};
$('#password-file').onchange=async()=>{try{const file=$('#password-file').files[0];if(!file)return;if(file.size>4096)throw Error('口令文件过大。');$('#password').value=(await file.text()).trim();}catch(error){$('#unlock-message').textContent=error.message;}};
$('#unlock-form').onsubmit=async event=>{
 event.preventDefault();$('#unlock-button').disabled=true;
 try{await api('/api/unlock',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({password:$('#password').value})});$('#unlock-dialog').close();await loadStatus();message('签名私钥已解锁。',true);}
 catch(error){$('#unlock-message').textContent=error.message;}
 finally{$('#unlock-button').disabled=false;}
};

loadStatus().then(loadRecords).catch(error=>message(error.message));

$('#restore-records').onclick=async()=>{
 const dialog=$('#restore-dialog'),select=$('#backup-select');
 select.replaceChildren();$('#restore-message').textContent='正在读取自动备份…';$('#restore-button').disabled=true;
 dialog.showModal();
 try{
  const backups=await(await api('/api/backups')).json();
  for(const backup of backups){const option=document.createElement('option');option.value=backup.name;option.textContent=date(backup.savedAt)+' · '+backup.records+' 条记录';select.append(option);}
  $('#restore-message').textContent=backups.length?'':'暂无自动备份，首次签发后会生成备份。';
  $('#restore-button').disabled=!backups.length;
 }catch(error){$('#restore-message').textContent=error.message;}
};
$('#close-restore').onclick=()=>$('#restore-dialog').close();
$('#restore-form').onsubmit=async event=>{
 event.preventDefault();$('#restore-button').disabled=true;
 try{
  await api('/api/backups/restore',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({name:$('#backup-select').value,confirm:true})});
  $('#restore-dialog').close();await loadRecords();message('签发记录已恢复，恢复前的文件已保留备份。',true);
 }catch(error){$('#restore-message').textContent=error.message;}
 finally{$('#restore-button').disabled=false;}
};
