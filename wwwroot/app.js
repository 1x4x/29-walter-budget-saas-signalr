'use strict';
const $ = s => document.querySelector(s);
const el = (tag, cls, text) => {const e=document.createElement(tag);if(cls)e.className=cls;if(text!==undefined)e.textContent=text;return e};
const money = v => new Intl.NumberFormat('sv-SE',{maximumFractionDigits:2}).format(v)+' kr';
let csrf='', user=null, workspaces=[], workspace=null, board=null, history={}, registerMode=false, socket=null, socketTimer=null, presence=[], cursorCache=new Map(), refreshTimer=null, pending=0, writing=false, currentMonth='', reconnectDelay=1000;
const scheduled=new Map();
const myConnectionIds=new Set();

function toast(message){const t=$('#toast');t.textContent=message;t.classList.add('visible');clearTimeout(toast.timer);toast.timer=setTimeout(()=>t.classList.remove('visible'),4500)}
async function request(path,method='GET',data){
  const init={method,credentials:'same-origin',headers:{}};
  if(method!=='GET')init.headers['X-CSRF-TOKEN']=csrf;
  if(data!==undefined){init.headers['Content-Type']='application/json';init.body=JSON.stringify(data)}
  const r=await fetch(path,init);const raw=await r.text();let value;try{value=raw?JSON.parse(raw):null}catch{value=raw}
  if(!r.ok)throw Error(value?.error|| (typeof value==='string'?value:null) || 'Request failed ('+r.status+')');
  return value;
}
async function session(){const s=await request('/api/session');csrf=s.csrf;user=s.user}
function showAuth(){closeLive();$('#auth').hidden=false;$('#dashboard').hidden=true;$('#top-actions').hidden=true}
function showApp(){$('#auth').hidden=true;$('#dashboard').hidden=false;$('#top-actions').hidden=false;$('#who').textContent=user.displayName}
function changeAuthMode(mode){registerMode=mode;$('#name-row').hidden=!mode;$('#auth-title').textContent=mode?'Create an account':'Welcome back';$('#auth-intro').textContent=mode?'Your own secure space for better money decisions.':'Sign in to your private budgets.';$('#auth-submit').textContent=mode?'Create account':'Sign in';$('#auth-toggle').textContent=mode?'Already registered? Sign in':'New here? Create an account';$('#password').autocomplete=mode?'new-password':'current-password'}
$('#auth-toggle').onclick=()=>changeAuthMode(!registerMode);
$('#auth-form').onsubmit=async ev=>{ev.preventDefault();$('#auth-error').textContent='';$('#auth-submit').disabled=true;try{
  const path=registerMode?'/api/auth/register':'/api/auth/login';
  await request(path,'POST',{email:$('#email').value,displayName:$('#display-name').value,password:$('#password').value});
  $('#password').value='';await session();await start();
}catch(e){$('#auth-error').textContent=e.message}finally{$('#auth-submit').disabled=false}};
$('#copy-user-id').onclick=async()=>{if(!user)return;try{await navigator.clipboard.writeText(user.id);toast('Account ID copied. Share it only with people you want to collaborate with.')}catch{prompt('Copy your account ID:',user.id)}};
$('#password-form').onsubmit=async ev=>{ev.preventDefault();try{await request('/api/account/change-password','POST',{currentPassword:$('#old-password').value,newPassword:$('#new-password').value});$('#old-password').value='';$('#new-password').value='';await session();toast('Password updated; older sessions were revoked.')}catch(e){toast(e.message)}};
function downloadJson(data,filename){
  const url=URL.createObjectURL(new Blob([JSON.stringify(data,null,2)],{type:'application/json'}));
  const link=el('a');
  link.href=url;
  link.download=filename;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(()=>URL.revokeObjectURL(url),5000);
}
$('#export-data').onclick=async()=>{
  try{downloadJson(await request('/api/account/export'),'walter-budget-export-'+new Date().toISOString().slice(0,10)+'.json')}
  catch(e){toast(e.message)}
};

// Only transfer budget content, never account information, permissions or source IDs.
function portableCard(card){
  if(typeof card?.name!=='string'||card.name.length>100||!Array.isArray(card.items)||card.items.length>20)
    throw Error('Invalid budget. Check the name and the 20-item limit.');
  const items=card.items.map(item=>{
    if(typeof item?.name!=='string'||item.name.length>200||!Number.isFinite(item.amount)||
       Math.abs(item.amount)>1e12||Number(item.amount.toFixed(2))!==item.amount||
       typeof item.paid!=='boolean'||(item.paid&&item.amount>=0))
      throw Error('Invalid item in '+card.name+'. Check the name, amount and paid status.');
    return {name:item.name,amount:item.amount,paid:item.paid};
  });
  return {name:card.name,items};
}
$('#export-budgets').onclick=async()=>{
  const id=workspace.id;
  try{
    flush();
    await commitQueue;
    if($('#save-status').textContent==='Save failed')throw Error('Save your changes before exporting.');
    const snapshot=await request('/api/workspaces/'+id+'/board');
    if(workspace?.id!==id)return;
    const budgets=snapshot.budgets.map(portableCard);
    downloadJson({month:snapshot.month,budgets},'walter-budgets-'+snapshot.month+'.json');
  }catch(e){toast(e.message)}
};

const importDialog=$('#import-dialog'),fileInput=$('#budget-file');
const selectAll=$('#select-all'),confirmImport=$('#confirm-import');
let choices=[],destination=null;
$('#import-budgets').onclick=()=>fileInput.click();
$('#cancel-import').onclick=()=>importDialog.close();
importDialog.onclose=()=>{
  choices=[];
  destination=null;
  $('#import-list').replaceChildren();
};
function updateSelection(){
  const count=choices.filter(c=>c.box.checked).length;
  const room=Math.max(0,workspace.maxBudgets-board.budgets.length);
  selectAll.checked=count===choices.length;
  selectAll.indeterminate=count>0&&!selectAll.checked;
  $('#import-count').textContent=count+' selected · '+room+' available slots';
  $('#import-error').textContent=count>room?'Select fewer budgets or free up space first.':'';
  confirmImport.disabled=!count||count>room;
}
selectAll.onchange=()=>{
  for(const c of choices)c.box.checked=selectAll.checked;
  updateSelection();
};
fileInput.onchange=async()=>{
  const file=fileInput.files[0],id=workspace?.id;
  fileInput.value='';
  if(!file||!id)return;
  try{
    if(file.size>32*1024*1024)throw Error('Choose a JSON file smaller than 32 MB.');
    const data=JSON.parse(await file.text());
    if(workspace?.id!==id)return;
    const groups=Array.isArray(data?.ownedWorkspaces)?data.ownedWorkspaces:[data];
    const rows=[];
    for(const group of groups){
      if(!Array.isArray(group?.budgets))throw Error('Choose a Walter Budget JSON export.');
      for(const card of group.budgets){
        const budget=portableCard(card);
        const box=el('input');
        box.type='checkbox';
        box.checked=true;
        box.onchange=updateSelection;
        const label=el('label','choice');
        const source=[group.workspace?.name,group.month].filter(Boolean).join(' · ');
        const text=el('span','',budget.name||'Untitled budget');
        text.append(el('br'),el('small','muted',[source,budget.items.length+' items',money(summaryFor(budget).total)].filter(Boolean).join(' · ')));
        label.append(box,text);
        rows.push({budget,box,label});
      }
    }
    if(!rows.length)throw Error('This file has no current budgets.');
    destination=id;
    choices=rows;
    $('#import-list').replaceChildren(...rows.map(r=>r.label));
    $('#import-info').textContent='Add copies to '+workspace.name+' for '+board.month+'. Existing budgets and history stay unchanged. Paid marks are kept.';
    updateSelection();
    importDialog.showModal();
  }catch(e){toast(e instanceof SyntaxError?'Choose a valid JSON export.':e.message)}
};
confirmImport.onclick=async()=>{
  const id=destination;
  if(!id||workspace?.id!==id)return importDialog.close();
  const budgets=choices.filter(c=>c.box.checked).map(c=>c.budget);
  confirmImport.disabled=true;
  try{
    flush();
    await commitQueue;
    if(workspace?.id!==id||!importDialog.open)return;
    await request('/api/workspaces/'+id+'/operations','POST',{type:'importBudgets',budgets});
    importDialog.close();
    toast('Imported '+budgets.length+(budgets.length===1?' budget.':' budgets.'));
    syncLater();
  }catch(e){
    $('#import-error').textContent=e.message;
    confirmImport.disabled=false;
  }
};

$('#logout').onclick=async()=>{
  const button=$('#logout');
  button.disabled=true;
  try{
    flush();
    await commitQueue;
    await request('/api/auth/logout','POST');
    // Discard the previous workspace and start with a fresh sign-in form and token.
    closeLive();
    location.reload();
  }catch(e){
    button.disabled=false;
    toast(e.message);
  }
};
$('#create-workspace').onclick=async()=>{const name=prompt('New workspace name:');if(!name?.trim())return;try{const ws=await request('/api/workspaces','POST',{name:name.trim()});await loadWorkspaces(ws.id)}catch(e){toast(e.message)}};
$('#workspace-select').onchange=()=>openWorkspace($('#workspace-select').value);
$('#add-budget').onclick=()=>op({type:'addBudget'},true);
$('#history-month').onchange=showHistory;
$('#admin-refresh').onclick=loadAdmin;
$('#invite-form').onsubmit=async ev=>{ev.preventDefault();try{await request('/api/workspaces/'+workspace.id+'/members','POST',{userId:$('#invite-email').value,role:$('#invite-role').value});$('#invite-email').value='';await loadWorkspaces(workspace.id);toast('Member added.')}catch(e){toast(e.message)}};

async function start(){showApp();await loadWorkspaces()}
async function loadWorkspaces(prefer){workspaces=await request('/api/workspaces');const select=$('#workspace-select');select.replaceChildren();for(const w of workspaces)select.add(new Option(w.name,w.id));
  const wanted=prefer||workspace?.id;const target=workspaces.some(w=>w.id===wanted)?wanted:workspaces[0]?.id;if(target){select.value=target;await openWorkspace(target)}else{board=null;workspace=null;$('#boards').replaceChildren();toast('No available workspaces. Create one to begin.')}}
async function openWorkspace(id){closeLive();workspace=workspaces.find(w=>w.id===id);if(!workspace)return;$('#workspace-select').value=id;await fetchBoard(true);await loadHistory();renderMembers();if(user?.isAdmin)await loadAdmin();openLive(id)}
async function fetchBoard(force=false){if(!workspace)return;const id=workspace.id;const next=await request('/api/workspaces/'+id+'/board');if(workspace?.id!==id)return;workspace=next.workspace;
  if(!force && (pending || scheduled.size || $('#boards .dragging'))){
    writing=true;
    syncLater();
    return;
  }
  const editing=!force && document.activeElement?.matches('#boards input');
  if(editing){
    // Existing input handlers close over these objects. Keep their references during live edits.
    const cards=new Map(board.budgets.map(b=>[b.id,b]));
    next.budgets=next.budgets.map(incoming=>{
      const current=cards.get(incoming.id);
      if(!current)return incoming;
      const items=new Map(current.items.map(i=>[i.id,i]));
      const updated=incoming.items.map(i=>Object.assign(items.get(i.id)??{},i));
      return Object.assign(current,incoming,{items:updated});
    });
  }
  board={month:next.month,revision:next.revision,budgets:next.budgets};
  $('#export-budgets').disabled=!board.budgets.length;
  $('#import-budgets').disabled=workspace.role==='Viewer';
  if(importDialog.open&&destination!==id)importDialog.close();
  $('#month-label').textContent='Current month · '+board.month;$('#plan-badge').textContent=workspace.plan.toUpperCase()+' PLAN';$('#add-budget').disabled=workspace.role==='Viewer'||board.budgets.length>=workspace.maxBudgets;
  if(editing){patchVisible();writing=true;return}
  if($('#boards .dragging')){writing=true;return}
  const focused=document.activeElement?.closest('#boards .grip')?.parentElement.dataset.itemId;
  renderBudgets();writing=false;
  if(focused)$('#boards [data-item-id="'+CSS.escape(focused)+'"] .grip')?.focus();
}
async function loadHistory(){if(!workspace)return;const id=workspace.id;history=await request('/api/workspaces/'+id+'/history');const s=$('#history-month'), prev=s.value;s.replaceChildren();const months=Object.keys(history).sort().reverse();if(!months.length)s.add(new Option('No archived months yet',''));for(const m of months)s.add(new Option(m,m));if(months.includes(prev))s.value=prev;showHistory()}
function showHistory(){const month=$('#history-month').value;const root=$('#history-boards');root.replaceChildren();if(!history[month]?.length){root.append(el('p','muted','Your first monthly snapshot will appear when the calendar month changes.'));return}drawCards(root,history[month],true)}
function summaryFor(b){const income=b.items.filter(i=>i.amount>0).reduce((s,i)=>s+i.amount,0);const costs=b.items.filter(i=>i.amount<0).reduce((s,i)=>s-i.amount,0);const paid=b.items.filter(i=>i.amount<0&&i.paid).reduce((s,i)=>s-i.amount,0);const total=b.items.reduce((s,i)=>s+i.amount,0);return {income,costs,paid,total}}
function totals(box,b){const s=summaryFor(b);box.querySelector('[data-total-income]').textContent=money(s.income);box.querySelector('[data-total-costs]').textContent=money(s.costs);box.querySelector('[data-total-paid]').textContent=money(s.paid);const sum=box.querySelector('[data-total-sum]');sum.textContent=money(s.total);sum.className=s.total<0?'negative':'positive'}
function renderBudgets(){const root=$('#boards');root.replaceChildren();drawCards(root,board.budgets,false)}
function patchVisible(){
  // Update unrelated live fields without stealing a collaborator's keyboard focus.
  for(const box of $('#boards').children){
    const b=board.budgets.find(x=>x.id===box.dataset.budgetId);if(!b)continue;
    const name=box.querySelector('[data-budget-name]');
    if(name&&document.activeElement!==name)name.value=b.name;
    for(const row of box.querySelectorAll('[data-item-id]')){
      const i=b.items.find(x=>x.id===row.dataset.itemId);if(!i)continue;
      const title=row.querySelector('[data-item-name]'),amount=row.querySelector('[data-item-amount]'),check=row.querySelector('.paid-check');
      if(title&&document.activeElement!==title)title.value=i.name;
      if(amount&&document.activeElement!==amount){amount.value=i.amount===0?'':(i.amount>0?'+':'')+i.amount;amount.classList.toggle('negative',i.amount<0);amount.classList.toggle('positive',i.amount>=0)}
      if(check&&document.activeElement!==check){check.checked=!!i.paid;check.hidden=i.amount>=0;check.disabled=workspace.role==='Viewer'||check.hidden}
    }
    totals(box,b);
  }
}
function field(value,label,css,disabled,onChange){const e=el('input',css);e.value=value;e.setAttribute('aria-label',label);e.disabled=disabled;if(onChange){e.addEventListener('input',()=>onChange(e.value));e.addEventListener('blur',()=>{flush();if(writing)syncLater()})}return e}
function action(text,cls,title,fn){const b=el('button',cls,text);b.type='button';b.title=title;b.setAttribute('aria-label',title);b.onclick=fn;return b}
function enableReordering(list,budgetId){
  let drag;
  const rows=()=>Array.from(list.children);
  function save(row){
    rows().forEach((r,n)=>r.querySelector('.item-name').setAttribute('aria-label','Item '+(n+1)+' name'));
    op({type:'moveItem',budgetId,itemId:row.dataset.itemId,value:row.nextElementSibling?.dataset.itemId||''},true);
  }
  list.onkeydown=e=>{
    if(!e.target.matches('.grip')||!['ArrowUp','ArrowDown'].includes(e.key)||drag)return;
    e.preventDefault();
    const row=e.target.parentElement, up=e.key==='ArrowUp';
    const target=up?row.previousElementSibling:row.nextElementSibling;
    if(!target)return;
    list.insertBefore(row,up?target:target.nextElementSibling);
    e.target.focus();
    save(row);
  };
  list.onpointerdown=e=>{
    if(drag||!e.target.matches('.grip')||e.button!==0||!e.isPrimary)return;
    const row=e.target.parentElement;
    list.setPointerCapture(e.pointerId);
    drag={id:e.pointerId,row,next:row.nextElementSibling};
    row.classList.add('dragging');
  };
  list.onpointermove=e=>{
    if(drag?.id!==e.pointerId)return;
    const {row}=drag;
    const next=rows().find(r=>{
      const rect=r.getBoundingClientRect();
      return r!==row&&e.clientY<rect.top+rect.height/2;
    })||null;
    if(next!==row.nextElementSibling)list.insertBefore(row,next);
    if(e.clientY<40||e.clientY>innerHeight-40)window.scrollBy(0,e.clientY<40?-14:14);
  };
  list.onpointerup=list.onlostpointercapture=list.onpointercancel=e=>{
    if(drag?.id!==e.pointerId)return;
    const {row,next}=drag;
    drag=null;
    row.classList.remove('dragging');
    if(e.type!=='pointerup')list.insertBefore(row,next);
    else if(row.nextElementSibling!==next)save(row);
    if(writing)syncLater();
  };
}
const shareDialog=$('#share-budget-dialog');
const sharePreview=$('#share-preview');
const shareHint=$('#share-hint');
const discordButton=$('#share-discord');
const shareDevice=$('#share-device');
function budgetMessage(b,month){
  const clean=value=>value.replace(/[\u0000-\u001f\u007f]+/g,' ').trim();
  const title=(clean(b.name)||'Budget')+' · '+month;
  const lines=[title,'Amounts in SEK',''];
  b.items.forEach((item,index)=>{
    const label=clean(item.name);
    if(!label&&item.amount===0)return;
    const status=item.amount<0?(item.paid?' · Paid':' · Unpaid'):'';
    lines.push((label||'Item '+(index+1))+'  '+(item.amount>0?'+':'')+money(item.amount)+status);
  });
  const s=summaryFor(b);
  lines.push('','Total Income    '+money(s.income),'Total costs     '+money(s.costs),
    'Total paid      '+money(s.paid),'Total sum       '+money(s.total));
  return {title,text:lines.join('\n')};
}
function discordMessages(text){
  // Keep whole rows together and prevent names from triggering mentions or closing the code block.
  const chunks=[];
  let chunk='';
  for(const line of text.replaceAll('`','ˋ').replaceAll('@','@\u200b').split('\n')){
    if(chunk.length+line.length>1900){chunks.push(chunk);chunk=''}
    chunk+=line+'\n';
  }
  chunks.push(chunk);
  return chunks.map((part,n)=> (chunks.length>1?'Part '+(n+1)+'/'+chunks.length+'\n':'')+'```\n'+part+'```');
}
function openShare(b,month){
  const {title,text}=budgetMessage(b,month);
  const parts=discordMessages(text);
  let index=0;
  sharePreview.value=text;
  sharePreview.scrollTop=0;
  const mail=$('#share-email');
  mail.href='mailto:?subject='+encodeURIComponent(title)+'&body='+encodeURIComponent(text.replaceAll('\n','\r\n'));
  shareHint.textContent='Choose a recipient in your email app, or copy and paste into a Discord DM or channel.';
  if(mail.href.length>1900)shareHint.textContent='Long message. If your email app cuts off the draft, attach the text file instead.';
  function updateButton(){
    discordButton.textContent=parts.length===1?'Copy for Discord':'Copy Discord part '+(index+1)+' of '+parts.length;
  }
  updateButton();
  discordButton.onclick=async()=>{
    const part=parts[index];
    try{
      await navigator.clipboard.writeText(part);
      if(!shareDialog.open||sharePreview.value!==text)return;
      const more=index+1<parts.length;
      shareHint.textContent=more?'Copied part '+(index+1)+'. Paste it into Discord, then copy the next part.':'Copied. Paste into your Discord DM or channel and press Send.';
      index=more?index+1:0;
      updateButton();
    }catch{
      sharePreview.value=part;
      sharePreview.select();
      shareHint.textContent='Copy the selected text manually and paste it into Discord.';
      index=(index+1)%parts.length;
      updateButton();
    }
  };
  shareDevice.hidden=typeof navigator.share!=='function';
  shareDevice.onclick=async()=>{
    try{await navigator.share({text})}
    catch(e){if(e.name!=='AbortError')shareHint.textContent='Sharing unavailable. Use Email draft or Copy for Discord.'}
  };
  $('#share-file').onclick=()=>{
    const url=URL.createObjectURL(new Blob([text],{type:'text/plain;charset=utf-8'}));
    const a=el('a');
    a.href=url;
    a.download='budget-'+month+'.txt';
    a.click();
    setTimeout(()=>URL.revokeObjectURL(url),5000);
  };
  shareDialog.showModal();
}
$('#close-share').onclick=()=>shareDialog.close();
shareDialog.onclose=()=>{
  sharePreview.value='';
  $('#share-email').removeAttribute('href');
  discordButton.onclick=shareDevice.onclick=$('#share-file').onclick=null;
};

function drawCards(root,budgets,readonly){for(const b of budgets){const canEdit=!readonly&&workspace.role!=='Viewer';const box=el('section','budget glass'), head=el('div','budget-head');box.dataset.budgetId=b.id;const budgetName=field(b.name,'Budget name','budget-name',!canEdit,value=>{b.name=value;scheduleOp('budget:'+b.id,{type:'renameBudget',budgetId:b.id,value})});budgetName.dataset.budgetName='';head.append(budgetName);if(canEdit)head.append(action('×','danger round','Remove budget',()=>{if(confirm('Delete '+b.name+' and all items?'))op({type:'removeBudget',budgetId:b.id},true)}));box.append(head);
   const itemList=el('div','items');b.items.forEach((i,j)=>{const row=el('div','item-row'),index=el('span','item-index',String(j+1));row.dataset.itemId=i.id;
     const title=field(i.name,'Item '+(j+1)+' name','item-name',!canEdit,value=>{i.name=value;scheduleOp('item-name:'+i.id,{type:'renameItem',budgetId:b.id,itemId:i.id,value})});
     title.dataset.itemName='';title.placeholder='Income or cost';
     const amount=field(i.amount===0?'':(i.amount>0?'+':'')+i.amount,'Amount for '+(i.name||'item '+(j+1)),'amount '+(i.amount<0?'negative':'positive'),!canEdit,value=>{
        const v=Number(value.trim().replace(',','.'));if(!Number.isFinite(v)||Math.abs(v)>1e12){amount.classList.add('invalid');return}
        amount.classList.remove('invalid');i.amount=Math.round(v*100)/100;if(i.amount>=0)i.paid=false;amount.classList.toggle('negative',i.amount<0);amount.classList.toggle('positive',i.amount>=0);check.checked=i.paid;check.hidden=i.amount>=0;check.disabled=!canEdit||check.hidden;totals(box,b);
        scheduleOp('item-amount:'+i.id,{type:'setAmount',budgetId:b.id,itemId:i.id,amount:i.amount});
     });amount.dataset.itemAmount='';amount.inputMode='decimal';amount.placeholder='0';
     const check=el('input','paid-check');check.type='checkbox';check.checked=!!i.paid;check.hidden=i.amount>=0;check.disabled=!canEdit||i.amount>=0;check.setAttribute('aria-label','Mark '+(i.name||'item')+' paid');check.onchange=()=>{flush();i.paid=check.checked;totals(box,b);op({type:'setPaid',budgetId:b.id,itemId:i.id,paid:i.paid})};
     if(canEdit&&b.items.length>1){
       const grip=action('⠿','item-index grip','Drag to reorder or use ↑ and ↓',null);
       grip.setAttribute('aria-label','Reorder '+(i.name||'item '+(j+1))+' with up or down arrows');
       row.append(grip);
     }else row.append(index);
     row.append(title,amount,check);
     if(canEdit)row.append(action('×','danger mini','Remove item',()=>{if((i.name||i.amount)&&!confirm('Delete '+(i.name||'this item')+'?'))return;op({type:'removeItem',budgetId:b.id,itemId:i.id},true)}));
     else row.append(el('span'));itemList.append(row)});
   if(canEdit)enableReordering(itemList,b.id);
   box.append(itemList);
   if(canEdit)box.append(action('+ Add item ('+b.items.length+'/20)','add-item','Add income or cost item',()=>op({type:'addItem',budgetId:b.id},true)));
   const summary=el('div','summary');for(const [label,key] of [['Total Income','income'],['Total costs','costs'],['Total paid','paid']]){const r=el('div','summary-row'),left=el('span','muted',label),right=el('strong');right.dataset['total'+key[0].toUpperCase()+key.slice(1)]='';r.append(left,right);if(key==='paid'&&canEdit)left.append(action('↻','reset','Reset paid costs',()=>{if(confirm('Reset paid expenses in '+b.name+'?'))op({type:'resetPaid',budgetId:b.id},true)}));summary.append(r)}
   const sumRow=el('div','total-row');sumRow.append(el('strong','','Total sum'));const sum=el('strong');sum.dataset.totalSum='';sumRow.append(sum);box.append(summary,sumRow);
   const month=readonly?$('#history-month').value:board.month;
   if(canEdit){
     const duplicate=action('Duplicate budget','share-budget','Duplicate budget',()=>{
       flush();
       op({type:'duplicateBudget',budgetId:b.id},true);
     });
     duplicate.disabled=board.budgets.length>=workspace.maxBudgets;
     if(duplicate.disabled)duplicate.title='Budget limit reached for your plan';
     box.append(duplicate);
   }
   box.append(action('↗ Share budget','share-budget','Share budget',()=>openShare(b,month)));
   root.append(box);totals(box,b)}
}
const inputOps=new Map();
function scheduleOp(key,payload){
  inputOps.set(key,payload);
  clearTimeout(scheduled.get(key));
  $('#save-status').textContent='Unsaved changes';
  scheduled.set(key,setTimeout(()=>sendScheduled(key),280));
}
function sendScheduled(key){
  scheduled.delete(key);
  const payload=inputOps.get(key);
  inputOps.delete(key);
  if(payload)op(payload);
}
function flush(){
  for(const [key,timer] of scheduled){
    clearTimeout(timer);
    sendScheduled(key);
  }
}
let commitQueue=Promise.resolve();
async function op(payload,structural=false){
  if(!workspace||workspace.role==='Viewer')return;
  const wsId=workspace.id;
  pending++;
  $('#save-status').textContent='Saving…';
  // Serialize writes from this browser. Server applies atomic item-level operations.
  commitQueue=commitQueue.catch(()=>{}).then(async()=>{
    try{
      await request('/api/workspaces/'+wsId+'/operations','POST',payload);
      $('#save-status').textContent='Saved';
    }catch(e){
      $('#save-status').textContent='Save failed';
      toast(e.message);
    }finally{
      pending--;
      if(structural||(!pending&&!document.activeElement?.matches('.budget input')))syncLater();
    }
  });
  return commitQueue;
}
let syncTimer;
function syncLater(){
  clearTimeout(syncTimer);
  syncTimer=setTimeout(async()=>{
    if(!workspace||pending){writing=true;return}
    try{
      const focused=!!document.activeElement?.matches('.budget input');
      await fetchBoard(false);
      if(!focused){await loadHistory();renderMembers()}
    }catch(e){toast(e.message)}
  },180);
}
document.addEventListener('focusout',ev=>{
  if(ev.target.matches('.budget input')){flush();syncLater()}
});
function renderMembers(){const root=$('#members');root.replaceChildren();for(const m of workspace.members){const row=el('div','member');const avatar=el('span','avatar',(m.displayName||'?')[0].toUpperCase());const info=el('div');info.append(el('strong','',m.displayName),el('small','muted',m.email+' · '+m.role));row.append(avatar,info);if(workspace.role==='Owner'&&m.role!=='Owner')row.append(action('×','danger mini','Remove member',async()=>{if(!confirm('Remove '+m.displayName+'?'))return;try{await request('/api/workspaces/'+workspace.id+'/members/'+m.userId,'DELETE');await loadWorkspaces(workspace.id)}catch(e){toast(e.message)}}));root.append(row)}
  $('#invite-form').hidden=workspace.role!=='Owner';
}
async function loadAdmin(){if(!user?.isAdmin)return;$('#admin-panel').hidden=false;try{const data=await request('/api/admin/overview');$('#admin-summary').textContent=data.users+' users · '+data.workspaces.length+' workspaces';const root=$('#admin-workspaces');root.replaceChildren();for(const ws of data.workspaces){const row=el('div','admin-row');row.append(el('span','',ws.name+' · '+ws.memberCount+' members'));const s=el('select');for(const plan of ['Free','Pro','Team'])s.add(new Option(plan,plan));s.value=ws.plan;s.onchange=async()=>{try{await request('/api/admin/workspaces/'+ws.id+'/plan','PUT',{plan:s.value});toast('Plan updated.');await loadWorkspaces(workspace.id)}catch(e){toast(e.message)}};row.append(s);root.append(row)}}catch(e){toast(e.message)}}
function closeLive(){clearTimeout(socketTimer);if(socket){socket.onclose=null;socket.close();socket=null}presence=[];cursorCache.clear();$('#cursors').replaceChildren();$('#online-count').textContent='Offline';$('#live-indicator').textContent='● Offline';}
function openLive(id){const url=(location.protocol==='https:'?'wss://':'ws://')+location.host+'/hubs/board?workspaceId='+encodeURIComponent(id);
  const ws=new WebSocket(url);socket=ws;let ready=false;
  ws.onopen=()=>ws.send(JSON.stringify({protocol:'json',version:1})+'\x1e');
  ws.onmessage=e=>{for(const chunk of String(e.data).split('\x1e')){if(!chunk)continue;let msg;try{msg=JSON.parse(chunk)}catch{continue}
    if(msg.type===undefined){ready=true;reconnectDelay=1000;$('#live-indicator').textContent='● Live';continue}
    if(msg.type===1){const data=msg.arguments?.[0];switch(msg.target){
      case 'BoardUpdated':syncLater();break;
      case 'PresenceChanged':presence=data||[];$('#online-count').textContent=presence.length+' '+(presence.length===1?'person':'people')+' online';break;
      case 'CursorMoved':drawCursor(data);break;
      case 'CursorLeft':removeCursor(data);break;
      case 'AccessRevoked':toast('Your access was revoked.');closeLive();workspace=null;board=null;$('#boards').replaceChildren();loadWorkspaces();break;
      case 'CredentialsChanged':closeLive();session().then(()=>user?start():showAuth()).catch(()=>showAuth());break;
    }}else if(msg.type===7){$('#live-indicator').textContent='● Reconnecting';ws.close()}
  }};
  ws.onclose=()=>{if(socket!==ws)return;$('#live-indicator').textContent='● Reconnecting';socketTimer=setTimeout(()=>{if(workspace?.id===id)openLive(id)},reconnectDelay);reconnectDelay=Math.min(reconnectDelay*2,12000)};
  ws.onerror=()=>ws.close();
  ws._isReady=()=>ready;
}
function sendLive(target,args){if(socket?.readyState===WebSocket.OPEN&&socket._isReady?.())socket.send(JSON.stringify({type:1,target,arguments:args})+'\x1e')}
let lastCursor=0;
document.addEventListener('pointermove',e=>{if(!workspace||!board)return;const now=Date.now();if(now-lastCursor<90)return;lastCursor=now;sendLive('MoveCursor',[e.clientX/window.innerWidth*100,e.clientY/window.innerHeight*100])});
function removeCursor(id){const e=cursorCache.get(id);if(e)e.remove();cursorCache.delete(id)}
function drawCursor(data){if(!data?.connectionId||data.userId===user?.id)return;let node=cursorCache.get(data.connectionId);if(!node){node=el('div','remote-cursor');const arrow=el('span','cursor-arrow','➤'),label=el('span','cursor-label',data.name||'Collaborator');node.append(arrow,label);cursorCache.set(data.connectionId,node);$('#cursors').append(node)}
  node.style.left=data.x+'vw';node.style.top=data.y+'vh';node.style.setProperty('--cursor-hue',String([...data.userId].reduce((a,c)=>a+c.charCodeAt(0),0)%360));clearTimeout(node.timeout);node.timeout=setTimeout(()=>removeCursor(data.connectionId),8000)}
setInterval(()=>{sendLivePing();if(user&&workspace&&!document.hidden)checkMonth()},18000);
function sendLivePing(){if(socket?.readyState===WebSocket.OPEN&&socket._isReady?.())socket.send(JSON.stringify({type:6})+'\x1e')}
let checking=false;async function checkMonth(){if(checking)return;checking=true;try{const id=workspace.id;const b=await request('/api/workspaces/'+id+'/board');if(workspace?.id===id&&b.month!==board?.month){await fetchBoard(true);await loadHistory();toast('New month! Paid expenses have been reset.')}}catch{}finally{checking=false}}
document.addEventListener('visibilitychange',()=>{if(!document.hidden&&user&&workspace)checkMonth()});
session().then(()=>user?start():showAuth()).catch(e=>{showAuth();toast(e.message)});
