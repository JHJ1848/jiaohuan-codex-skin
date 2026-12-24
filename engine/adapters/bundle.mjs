import {readFileSync,statSync} from 'node:fs';
import {gunzipSync,deflateSync} from 'node:zlib';
import {mountEmber} from '../renderer/mount.mjs';
import {createEmberPlayer} from '../animation/ember.mjs';

const path=name=>new URL('../../'+name,import.meta.url);
const text=name=>readFileSync(path(name),'utf8').replace(/^\uFEFF/,'');
function png(bytes){
  if(bytes.length<24||bytes.length>8_000_000||bytes.readUInt32BE(0)!==0x89504e47||
     bytes.readUInt32BE(16)>4096||bytes.readUInt32BE(20)>4096)throw Error('PNG outside asset limits');
  return bytes.toString('base64');
}
function backgrounds(){
  const input=path('local/ember/reference.bin');
  if(statSync(input).size>24_000_000)throw Error('Local motif too large');
  const b=readFileSync(input);
  if(b.readUInt32LE()!==0x31535945||b.readUInt32LE(4)!==512||b.readUInt32LE(8)!==57)throw Error('Invalid motif');
  const frames=[];
  let at=12;
  for(let i=0;i<57;i++){
    const size=b.readUInt32LE(at);at+=4;
    if(size>4_000_000||at+size>b.length)throw Error('Motif truncated');
    frames.push(png(b.subarray(at,at+size)));at+=size;
  }
  if(at!==b.length)throw Error('Unexpected trailing data');
  return frames;
}
function flames(){
  const b=gunzipSync(readFileSync(path('skins/ember/flame.bin.gz')),{maxOutputLength:88_000_000});
  const count=b.readUInt32LE(4);
  if(b.readUInt32LE()!==0x464c4d32||count>32768||count===0)throw Error('Invalid track');
  let at=8;
  const palette=[],flames=[];
  for(let i=0;i<count;i++){
    const a=b[at+3],k=a?255/a:0;
    const channel=x=>Math.min(255,Math.round(x*k));
    palette.push(((a<<24)|(channel(b[at])<<16)|(channel(b[at+1])<<8)|channel(b[at+2]))>>>0);
    at+=4;
  }
  if(b.readUInt32LE(at)!==390)throw Error('Frame count mismatch');
  at+=4;
  for(let i=0;i<390;i++){
    const size=b.readUInt32LE(at);at+=4;
    if(!size||size%2||size>960*144*2||at+size>b.length)throw Error('Bad frame length');
    let pixels=0;
    for(let j=at;j<at+size;j+=2){
      const word=b.readUInt16LE(j);
      if(word<count)pixels++;else if(word>=32768)pixels+=word-32768;else throw Error('Bad palette index');
    }
    if(pixels!==960*144)throw Error('Bad frame area');
    flames.push(deflateSync(b.subarray(at,at+size),{level:2}).toString('base64'));
    at+=size;
  }
  if(at!==b.length)throw Error('Trailing frame data');
  return {palette,flames};
}
// Only fixed project-owned assets are serialized. Never load scripts from theme packages.
export function bundle({localArt=false}={}){
  const assets={oxide:'data:image/png;base64,'+png(readFileSync(path('skins/ember/oxide.png'))),
    art:localArt?backgrounds():[],...flames()};
  return {assets,selectors:JSON.parse(text('engine/adapters/selectors.json')),css:text('skins/ember/theme.css')};
}

// Accept a page-specific session supplied by a verified local host. The normal build
// does not open a debugging listener or change any Codex launch arguments.
export async function bindSession(session,options,{fixture=false}={}){
  const {frameTree:{frame}}=await session.send('Page.getFrameTree');
  const check=raw=>{
    const url=new URL(raw);
    return fixture?url.href==='about:blank':url.protocol==='app:'&&url.hostname==='codex'&&
      !url.username&&!url.password&&!url.port;
  };
  if(!check(frame.url))throw Error('Unexpected renderer origin');
  const {executionContextId:contextId}=await session.send('Page.createIsolatedWorld',{
    frameId:frame.id,worldName:'jiaohuan-ember-v1'});
  async function run(expression){
    const {result,exceptionDetails}=await session.send('Runtime.evaluate',{
      contextId,expression,returnByValue:true,awaitPromise:true});
    if(exceptionDetails)throw Error(exceptionDetails.exception?.description||'Renderer error');
    return result.value;
  }
  if(!check(await run('location.href')))throw Error('Renderer changed');
  const status=()=>run('globalThis.__jhEmberV1?.status()');
  const remove=()=>run('globalThis.__jhEmberV1?.remove()');
  if(await status())return {status,remove};
  const name='globalThis.__jhEmberPayload';
  const {assets,...base}=options;
  // Bound each CDP message, even for large local atlases. No persistent startup script.
  try{
    await run(name+'='+JSON.stringify({...base,assets:{flames:[],art:[],palette:assets.palette}})+';void 0');
    for(const k of ['flames','art']){
      for(let i=0;i<assets[k].length;i+=8){
        await run(name+'.assets.'+k+'.push(...'+JSON.stringify(assets[k].slice(i,i+8))+')');
      }
    }
    await run(name+'.assets.oxide='+JSON.stringify(assets.oxide)+';void 0');
    const result=await run('('+mountEmber.toString()+')('+name+','+createEmberPlayer.toString()+')');
    if(!result?.mounted)throw Error(result?.reason||'No primary composer');
    return {status,remove};
  }finally{await run('delete '+name);}
}
