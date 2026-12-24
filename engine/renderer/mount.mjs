// Isolated world entry point. Attach to verified native nodes, never to screen coordinates.
export function mountEmber(options,createPlayer) {
  const key='__jhEmberV1';
  if(globalThis[key])return globalThis[key].status();
  const {selectors,css,assets}=options;
  const q={};
  for(const [name,values] of Object.entries(selectors)){
    if(name==='revision')continue;
    q[name]=values.join(',');
    document.querySelector(q[name]); // reject malformed profiles before making changes
  }
  const omitted=q.secondary+','+q.blocked;
  function visible(el) {
    return el && !el.closest('[hidden],[inert],[aria-hidden=true],'+omitted) && el.getClientRects().length;
  }
  function primary(){
    let owner=null;
    for(const input of document.querySelectorAll(q.editor)){
      if(!visible(input))continue;
      const shell=input.closest(q.shell),body=input.closest(q.composer);
      if(!shell||!body||!shell.contains(body))continue;
      if(owner&&owner.body!==body)return null;
      owner={shell,body};
    }
    return owner;
  }
  if(!primary())return {mounted:false,reason:'main-ambiguous-or-missing'};
  const sheet=document.createElement('style');
  sheet.dataset.jhTheme='ember';sheet.textContent=css;
  document.head.append(sheet);
  if(!sheet.sheet){sheet.remove();return {mounted:false,reason:'style-blocked'};}
  const player=createPlayer(assets);
  const scene={editor:null,footer:null,paper:null,rows:[],busy:false,effort:.45};
  const bindings=new Map(), events=new AbortController(), fold=new Map();
  let dirty=0,paint=0,deadline=0,disposed=false,refreshes=0,frames=0;
  const media=matchMedia('(prefers-reduced-motion: reduce)');
  const sizes=new ResizeObserver(list=>{
    for(const entry of list){
      const node=entry.target,w=entry.contentRect.width,h=entry.contentRect.height;
      if(node===scene.paper){
        node.style.setProperty('--jh-diameter',Math.round(Math.min(420,w*.55,h*.65))+'px');
      }
      const binding=bindings.get(node);
      if(binding?.bolt)sizeBolt(binding,w,h);
    }
  });
  function canvas(slot,type,w,h) {
    const c=document.createElement('canvas');
    c.setAttribute('data-jh-'+type,'');c.width=w;c.height=h;
    c.context=c.getContext('2d',{alpha:true});slot.append(c);return c;
  }
  function sizeBolt(item,w,h){
    const scale=Math.min(devicePixelRatio,2);
    const x=Math.max(1,Math.min(2800,Math.round(w*scale))),y=Math.max(1,Math.min(650,Math.round(h*scale)));
    if(item.bolt.width!==x||item.bolt.height!==y){item.bolt.width=x;item.bolt.height=y;}
  }
  function element(parent,name){
    const child=document.createElement('span');child.setAttribute('data-jh-'+name,'');parent.append(child);
    return child;
  }
  function drop(node,ref){
    sizes.unobserve(node);
    ref.slot.remove();bindings.delete(node);
    for(const a of ['owner','live','static'])node.removeAttribute('data-jh-'+a);
  }
  function bind(node,role,wanted){
    if(!node)return null;
    wanted.add(node);
    const old=bindings.get(node);
    if(old&&old.slot.parentNode===node&&old.role===role)return old;
    if(old)drop(node,old);
    if(getComputedStyle(node).position==='static')node.setAttribute('data-jh-static','');
    node.setAttribute('data-jh-owner',role);
    const slot=element(node,'slot');slot.setAttribute('aria-hidden','true');slot.inert=true;
    const item={role,slot,node,next:0,flash:false};
    bindings.set(node,item);
    if(role==='editor'){
      if(assets.oxide)slot.style.setProperty('--jh-oxide','url("'+assets.oxide+'")');
      element(slot,'texture');item.dust=element(slot,'dust');
      const ring=element(slot,'ring');
      item.orbit=ring.getAnimations({subtree:true})[0];
      item.bolt=canvas(slot,'bolt',1,1);
    }
    if((role==='editor'||role==='account')&&assets.flames?.length)
      item.fire=canvas(slot,'fire',role==='editor'?960:480,role==='editor'?144:72);
    if(role==='editor'||role==='row')sizes.observe(node);
    return item;
  }
  function paper(next){
    if(scene.paper===next)return;
    if(scene.paper){
      sizes.unobserve(scene.paper);
      for(const a of ['paper','open'])scene.paper.removeAttribute('data-jh-'+a);
      for(const p of ['art','diameter','rays'])scene.paper.style.removeProperty('--jh-'+p);
    }
    scene.paper=next;
    if(next){next.setAttribute('data-jh-paper','');sizes.observe(next);}
  }
  function effortValue(body){
    const control=body.querySelector(q.effort);
    if(!control)return .45;
    const label=(control.getAttribute('data-reasoning-effort')||control.getAttribute('aria-label')||control.textContent).trim().toLowerCase();
    if(/extra[- ]?high|xhigh|极高|超高|max/.test(label))return 1;
    if(/high|高/.test(label))return .73;
    if(/low|低/.test(label))return .1;
    return .45;
  }
  function lastUsed(node){
    const stamp=node.getAttribute('data-last-used') || node.querySelector('time[datetime]')?.dateTime;
    if(!stamp)return 0;
    return Number(stamp)||Date.parse(stamp)||0;
  }
  function collapsed(node){
    if(node.closest('[hidden],[aria-hidden=true],[data-state=closed]'))return true;
    for(const [toggle,group] of fold){
      if(!toggle.isConnected){fold.delete(toggle);continue;}
      if(group.contains(node))return true;
    }
    return false;
  }
  function rows(rail,wanted){
    scene.rows.length=0;
    if(!rail)return;
    const entries=[];
    for(const node of rail.querySelectorAll(q.row)){
      if(node.matches(q.toggle)||node.closest(omitted)||collapsed(node))continue;
      const live=node.matches(q.running)||!!node.querySelector(q.running);
      entries.push({node,live,stamp:lastUsed(node)});
    }
    entries.sort((a,b)=>b.stamp-a.stamp);
    const limit=8;
    for(let i=0;i<entries.length;i++){
      const {node,live,stamp}=entries[i];
      if(i>=limit&&!live)continue;
      const ref=bind(node,'row',wanted);
      const age=stamp?Math.max(0,(Date.now()-stamp)/3600000):0;
      const weight=(.20+.55*Math.exp(-age/96)*Math.max(0,1-i/limit)).toFixed(3);
      if(ref.weight!==weight){ref.weight=weight;ref.slot.style.setProperty('--jh-weight',weight);}
      node.toggleAttribute('data-jh-live',live);
      if(live){
        if(!ref.bolt){
          ref.bolt=canvas(ref.slot,'bolt',1,1);sizeBolt(ref,node.clientWidth,node.clientHeight);
        }
        scene.rows.push(ref);
      }else if(ref.bolt){ref.bolt.remove();ref.bolt=null;ref.flash=false;}
    }
  }
  function update(){
    dirty=0;if(disposed||document.hidden)return;
    refreshes++;
    const focus=primary(),wanted=new Set();
    const rail=[...document.querySelectorAll(q.sidebar)].find(visible);
    scene.editor=bind(focus?.body,'editor',wanted);
    scene.footer=bind(rail?.querySelector(q.account),'account',wanted);
    const viewport=focus?.body.closest(q.viewport) ||
      (focus&&[...focus.shell.querySelectorAll(q.viewport)].find(visible));
    paper(viewport&&visible(viewport)&&assets.art?.length?viewport:null);
    const head=focus&&[...focus.shell.querySelectorAll(q.header)].find(visible);
    if(head)bind(head,'header',wanted);
    scene.busy=!!(focus && (focus.body.matches(q.running)||[...focus.body.querySelectorAll(q.stop)].some(visible)));
    scene.effort=focus?effortValue(focus.body):.45;
    rows(rail,wanted);
    for(const [host,item] of bindings)if(!wanted.has(host))drop(host,item);
    schedule();
  }
  function schedule(){
    if(!disposed&&!document.hidden&&!paint&&bindings.size)paint=requestAnimationFrame(loop);
  }
  function loop(now){
    paint=0;
    if(disposed||document.hidden)return;
    if(now>=deadline-.3){
      const step=1000/(media.matches?10:120);
      deadline=deadline&&now-deadline<step?deadline+step:now+step;
      player.tick(now,scene);frames++;
    }
    if(!media.matches&&(scene.editor||scene.footer||scene.rows.length))schedule();
  }
  function invalidate(){
    if(dirty||document.hidden||disposed)return;
    dirty=1;
    // Mutation delivery can run after the frame callback queue was captured.
    // Rebind replacements in this microtask checkpoint, before layout/paint.
    queueMicrotask(update);
  }
  const structural=[q.shell,q.composer,q.viewport,q.editor,q.header,q.sidebar,q.account,q.toggle,q.row,q.stop,q.running,q.effort].join(',');
  function affects(node){
    return node.nodeType===1&&!node.matches('[data-jh-slot]')&&
      (node.matches(structural)||!!node.querySelector(structural));
  }
  const watch=new MutationObserver(changes=>{
    for(const rec of changes){
      const el=rec.target;
      if(el.nodeType!==1||el.closest('[data-jh-slot]'))continue;
      if(rec.type==='attributes'){
        if(rec.attributeName==='aria-expanded'&&el.matches(q.toggle))markFold(el,el.getAttribute('aria-expanded')==='false');
        if(el.matches(structural)||bindings.has(el)||el.closest(q.row+','+q.composer)||
           el.contains(scene.editor?.node||null)||rec.attributeName==='aria-expanded')invalidate();
      }else if(el.matches(q.effort)||(bindings.has(el)&&!bindings.get(el).slot.isConnected)||
          Array.prototype.some.call(rec.addedNodes,affects)||Array.prototype.some.call(rec.removedNodes,affects))invalidate();
    }
  });
  function markFold(toggle,closed){
    const group=document.getElementById(toggle.getAttribute('aria-controls')||'') ||
      toggle.parentElement?.querySelector(':scope > [role=group],:scope > [data-folder-content]');
    if(!closed||!group){fold.delete(toggle);return;}
    fold.set(toggle,group);
    for(const [owner,ref] of bindings)if(ref.role==='row'&&group.contains(owner))drop(owner,ref);
  }
  const listen=(target,event,fn)=>target.addEventListener(event,fn,{capture:true,passive:true,signal:events.signal});
  listen(document,'click',event=>{
    const toggle=event.target.closest?.(q.toggle);
    if(toggle){
      const wasOpen=toggle.getAttribute('aria-expanded')==='true';
      markFold(toggle,wasOpen);
      queueMicrotask(()=>{if(toggle.getAttribute('aria-expanded')==='true')fold.delete(toggle);invalidate();});
    }
  });
  listen(document,'input',e=>{
    if(scene.editor?.node.contains(e.target)&&e.target.closest(q.editor))player.input(scene.editor);
  });
  listen(document,'visibilitychange',()=>{
    document.documentElement.toggleAttribute('data-jh-paused',document.hidden);
    if(document.hidden){cancelAnimationFrame(paint);paint=dirty=deadline=0;}
    else invalidate();
  });
  listen(media,'change',invalidate);
  const api={
    status:()=>({mounted:!!scene.editor,paper:!!scene.paper,rows:scene.rows.length,bindings:bindings.size,
      busy:scene.busy,effort:scene.effort,refreshes,frames,...player.metrics()}),
    remove:()=>{
      disposed=true;watch.disconnect();events.abort();sizes.disconnect();cancelAnimationFrame(paint);
      for(const [node,item] of bindings)drop(node,item);
      paper(null);fold.clear();sheet.remove();player.dispose();
      document.documentElement.removeAttribute('data-jh-paused');delete globalThis[key];return true;
    }
  };
  try{
    update();
    watch.observe(document.documentElement,{subtree:true,childList:true,attributes:true,
      attributeFilter:['aria-expanded','aria-busy','aria-hidden','data-running','data-state','hidden','data-last-used',
        'data-reasoning-effort','data-sidebar-thread-id','aria-label','class']});
    globalThis[key]=api;
    return api.status();
  }catch(err){api.remove();throw err;}
}
