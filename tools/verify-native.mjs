import {createRequire} from 'node:module';
import assert from 'node:assert/strict';
import {mkdir} from 'node:fs/promises';
import {fileURLToPath} from 'node:url';
import {bundle,bindSession} from '../engine/adapters/bundle.mjs';
const require=createRequire(import.meta.url);
const {chromium}=require('playwright');
const localArt=process.argv.includes('--local-art');
const assets=bundle({localArt});
const output=new URL(localArt?'../build/native/local/':'../build/native/standard/',import.meta.url);
await mkdir(output,{recursive:true});
const browser=await chromium.launch({headless:true});
const fixture='<!DOCTYPE html><meta charset="utf-8"><style>'+
  '*{box-sizing:border-box}body{margin:0;display:flex;background:#181818;color:#d5d4d4;font:15px Segoe UI,Microsoft YaHei;height:100vh}'+
  'aside{background:#1e1e1e;width:284px;display:flex;flex-direction:column;padding:12px;border-right:1px solid #333}'+
  'button{color:inherit;background:transparent;border:0;text-align:left;font:inherit;cursor:pointer}#list{overflow:auto;flex:1}.sidebar-item{display:block;width:100%;height:37px;padding-left:15px}'+
  'main{flex:1;display:flex;flex-direction:column;min-width:0}header{padding:16px}#view{flex:1;overflow:auto;padding:25px 8%}#transcript{min-height:1600px;line-height:2}'+
  '.ComposerLayoutBody{position:relative;flex:none;height:110px;margin:84px auto 18px;width:90%;border-radius:20px;background:#242122;padding:14px}.ProseMirror{height:55px;outline:0}'+
  '#rail{width:320px;border-left:1px solid #303030}.group{overflow:hidden;transition:height .25s}#tip,#preview{position:fixed;background:#313131;border:1px solid #474747;border-radius:14px;padding:11px;z-index:4}'+
  '#tip{left:180px;bottom:48px}#preview{left:255px;bottom:38px;height:168px;width:308px}'+
  '#account{height:46px;margin-top:24px}#sample{background:#262626;border-radius:16px;padding:15px}#badge{color:#cb565f}'+
  '</style><aside class="app-shell-left-panel"><header>Codex</header><div id="list"><button data-folder-toggle aria-expanded="true" aria-controls="folder">⌄　Ember</button><div id="folder" class="group">'+
  Array.from({length:44},(_,i)=>'<button data-last-used="'+(Date.now()-3600000*i)+'" class="sidebar-item sidebar-thread-selected" data-running="'+(i===0||i===2)+'">'+
    (i===0?'渲染管线 · 运行中':i===2?'纹理检查 · 运行中':'项目会话　'+(i+1))+'</button>').join('')+
  '</div></div><button id="account" data-account-bar>个人账户　　　　　　　　　↓</button></aside>'+
  '<main data-app-shell-main-surface><header class="h-toolbar">Ember　 /　会话背景与图层检查</header><div class="thread-scroll-container" id="view"><div id="transcript">'+
  '<p>主会话 · 页面内容始终位于背景上方</p><p id="sample">代码、气泡和提示框保留原有层级。</p></div></div>'+
  '<div id="box" class="ComposerLayoutBody"><div class="ProseMirror" contenteditable="true"></div><span id="badge">＋　完全访问</span>　　　　<button data-reasoning-effort="low">低</button><button data-testid="stop-button" hidden>停止</button></div></main>'+
  '<div id="rail" data-panel="auxiliary"><div class="thread-scroll-container"><div class="ComposerLayoutBody"><div class="ProseMirror" contenteditable="true">辅助对话</div></div></div></div>'+
  '<div id="tip" role="tooltip">更新</div><div role="dialog" id="preview" hidden>会话预览<br><br>渲染管线与交互测试<br>输入框边缘位于卡片下方</div>';
try{
  for(const dpr of [1.5,1,2]){
    const p=await browser.newPage({viewport:{width:1410,height:820},deviceScaleFactor:dpr});
    const errors=[];
    p.on('pageerror',e=>errors.push(e.message));
    await p.setContent(fixture);
    const session=await p.context().newCDPSession(p);
    await assert.rejects(bindSession(session,assets),/origin/);
    const attach=()=>bindSession(session,assets,{fixture:true});
    const api=await attach();
    const wait=()=>p.evaluate(()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(()=>r()))));
    await wait();
    const initial=await api.status();
    assert.equal(initial.busy,false);assert.equal(initial.rows,2);
    assert.equal(await p.locator('[data-jh-owner=row]').count(),8);
    await p.focus('#rail .ProseMirror');
    assert.equal(await p.locator('#rail [data-jh-slot]').count(),0);
    assert.equal(await p.locator('#box > [data-jh-slot]').count(),1);
    assert.equal(await p.locator('#tip').evaluate(el=>{
      const r=el.getBoundingClientRect();return document.elementFromPoint(r.left+10,r.top+12)===el;
    }),true);
    const snap=await p.evaluate(async()=>{
      const scroll=document.querySelector('#list'),root=document.querySelector('#view');
      const row=document.querySelector('.sidebar-item'),slot=row.querySelector('[data-jh-slot]');
      let gap=0,missing=0;
      for(let n=0;n<35;n++){
        scroll.scrollTop=(n%7)*33;root.scrollTop=(n%12)*40;
        await new Promise(requestAnimationFrame);
        gap=Math.max(gap,Math.abs(slot.getBoundingClientRect().top-row.getBoundingClientRect().top-1));
        if(!slot.isConnected||!root.hasAttribute('data-jh-paper'))missing++;
      }
      scroll.scrollTop=root.scrollTop=0;return {gap,missing};
    });
    assert.equal(snap.gap,0);if(localArt)assert.equal(snap.missing,0);
    assert.equal((await api.status()).refreshes,initial.refreshes);
    const instant=await p.evaluate(()=>{
      const btn=document.querySelector('[data-folder-toggle]');
      btn.onclick=()=>btn.setAttribute('aria-expanded','false');btn.click();
      return document.querySelectorAll('#folder [data-jh-owner]').length;
    });
    assert.equal(instant,0);
    await wait();assert.equal(await p.locator('#folder [data-jh-owner]').count(),0);
    await p.evaluate(()=>document.querySelector('[data-folder-toggle]').setAttribute('aria-expanded','true'));
    await wait();assert.equal(await p.locator('#folder [data-jh-owner]').count(),8);
    const fit=await p.evaluate(async()=>{
      let gap=0;
      for(let i=0;i<22;i++){
        const rail=document.querySelector('#rail');rail.style.width=i%2?'350px':'115px';
        const current=document.querySelector('#box'),clone=current.cloneNode(true);
        clone.querySelector('[data-jh-slot]')?.remove();
        current.replaceWith(clone);
        await new Promise(requestAnimationFrame);
        const b=clone.getBoundingClientRect(),s=clone.querySelector('[data-jh-slot]')?.getBoundingClientRect();
        if(!s)return Infinity;
        gap=Math.max(gap,Math.abs(s.left-b.left),Math.abs(s.width-b.width));
      }
      return gap;
    });
    assert.equal(fit,0);
    await p.evaluate(()=>{
      document.querySelector('[data-testid=stop-button]').hidden=false;
      document.querySelector('#preview').hidden=false;
      document.querySelector('#view').className='dot';document.querySelector('#view').setAttribute('data-dot-viewport','');
    });
    await wait();
    assert.equal((await api.status()).busy,true);
    assert.equal((await api.status()).paper,localArt);
    assert.equal(await p.locator('#preview').evaluate(el=>{
      const r=el.getBoundingClientRect();return document.elementFromPoint(r.right-22,r.bottom-21)===el;
    }),true);
    await p.evaluate(()=>document.querySelector('[data-reasoning-effort]').setAttribute('data-reasoning-effort','xhigh'));
    await p.locator('#box .ProseMirror').fill('请继续检查账号提示、会话预览和输入框的层级。');
    await wait();assert.equal((await api.status()).effort,1);
    if(localArt)await p.waitForSelector('[data-jh-open]',{timeout:8500});
    if(dpr===1.5){
      const shot=name=>p.screenshot({path:fileURLToPath(new URL(name+'.png',output)),scale:'css'});
      await shot('stack');
      const before=await api.status();
      await p.evaluate(()=>{document.querySelector('#preview').hidden=document.querySelector('#tip').hidden=true;});
      await wait();
      await shot('clear');
      const after=await api.status();
      assert.equal(before.bindings,after.bindings);
      assert.ok(after.flameFrames>before.flameFrames);
      const again=await attach();
      assert.equal((await again.status()).bindings,before.bindings);
      assert.equal(await p.locator('[data-jh-theme]').count(),1);
    }
    const stats=await api.status();assert.ok(stats.flameFrames>0&&!stats.frameError);
    await p.evaluate(()=>document.querySelector('[data-testid=stop-button]').hidden=true);
    await wait();assert.equal((await api.status()).busy,false);
    assert.equal(await p.locator('[data-jh-open]').count(),0);
    await p.evaluate(()=>{
      const second=document.querySelector('main').cloneNode(true);
      second.querySelectorAll('[data-jh-slot]').forEach(x=>x.remove());
      second.querySelectorAll('[data-jh-owner]').forEach(x=>x.removeAttribute('data-jh-owner'));
      second.id='duplicate';
      document.body.append(second);
    });
    await wait();
    assert.equal((await api.status()).mounted,false);
    await p.evaluate(()=>document.querySelector('#duplicate').remove());
    await wait();assert.equal((await api.status()).mounted,true);
    await p.evaluate(()=>document.querySelector('main').remove());
    await wait();assert.equal((await api.status()).mounted,false);
    assert.equal(await p.locator('#rail [data-jh-slot]').count(),0);
    await api.remove();
    assert.equal(await p.locator('[data-jh-slot],[data-jh-paper],[data-jh-owner],[data-jh-theme]').count(),0);
    assert.deepEqual(errors,[]);
    console.log(JSON.stringify({dpr,scrollError:snap.gap,resizeError:fit,stats}));
    await p.close();
  }
}finally{await browser.close();}
