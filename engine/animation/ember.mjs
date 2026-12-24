// Standalone functions sent only to a renderer's isolated world. No host scripts,
// input text, application state stores or network API calls are required.
export function createEmberPlayer(assets) {
  const tile = document.createElement('canvas');
  tile.width=960; tile.height=144;
  const ink=tile.getContext('2d',{alpha:true});
  const image=ink.createImageData(960,144);
  const pixels=new Uint32Array(image.data.buffer);
  const packed=assets.flames || [];
  const colors=new Uint32Array(assets.palette || []);
  const bytes=b64=>Uint8Array.from(atob(b64),c=>c.charCodeAt(0));
  for(let i=0;i<packed.length;i++) packed[i]=new Blob([bytes(packed[i])]);
  let pending=false, last=-1, phase=0, frame=0, dead=false, fault=false;
  let speed=1, temp=0, started=0, eye=0, previous=0, lastSample=0;
  let lastInput=performance.now(), lastDust=-1, lastHeight=0, flashed=0;
  let previousArt=-1, previousPaper, haloStep=-1;
  const art=assets.art||[];
  const urls=art.map(data=>URL.createObjectURL(new Blob([bytes(data)],{type:'image/png'})));
  const transparent=document.createElement('canvas').toDataURL();
  const cssArt=urls.map(url=>'-webkit-cross-fade(url("'+url+'"),url("'+transparent+'"),90%)');
  // The source is the original flame track with independent, lossless deflate blocks.
  async function decode(index){
    if(pending||index===last||!packed.length||fault)return;
    pending=true;
    try{
      const stream=packed[index].stream().pipeThrough(new DecompressionStream('deflate'));
      const words=new Uint16Array(await new Response(stream).arrayBuffer());
      if(dead)return;
      pixels.fill(0);
      let p=0;
      for(let i=0;i<words.length;i++){
        const k=words[i];
        if(k&32768)p+=k&32767;
        else pixels[p++]=colors[k];
      }
      if(p!==pixels.length)throw Error('Invalid flame frame');
      ink.putImageData(image,0,0);
      last=index;frame++;
    }catch{ fault=true; }
    finally{pending=false;}
  }
  function drawFire(node){
    if(!node||last<0||node.last===last)return;
    node.last=last;
    const ctx=node.context;
    ctx.globalCompositeOperation='copy';
    ctx.drawImage(tile,0,0,node.width,node.height);
  }
  function arc(node, strength, narrow){
    if(!node)return;
    const c=node.context,w=node.width,h=node.height;
    c.clearRect(0,0,w,h);
    if(strength<=0)return;
    const x=w*(.09+Math.random()*.73), y=Math.random()>.5?2:h-2;
    const extent=(narrow?28:70)*(Math.random()+.65);
    const d=y>h/2?-1:1;
    c.beginPath();c.moveTo(x,y);
    for(let i=1;i<=9;i++){
      const a=x+extent*i/9,b=y+d*Math.random()*(narrow?6:10);
      c.lineTo(a,b);
      if(i===3||i===6){
        c.lineTo(a-5,b+d*2);c.lineTo(a-9,b+d*(narrow?4:8));c.moveTo(a,b);
      }
    }
    c.shadowColor='#9e0c1e';c.shadowBlur=narrow?2:5;c.globalAlpha=strength;
    c.strokeStyle=narrow?'#932332':'#b72a39';c.lineWidth=narrow?.85:1.25;c.stroke();
    c.globalAlpha=1;c.shadowBlur=0;
  }
  const metrics=()=>({flameFrames:frame,frameError:fault,heat:temp,rate:speed});
  function tick(now,scene) {
    const {editor,footer,paper,busy,effort,rows}=scene;
    const dt=previous?Math.min(.06,(now-previous)/1000):0;
    previous=now;
    if(!busy)started=0;
    else if(!started)started=now;
    const level=busy?.22+effort*.56+.22*Math.min(1,(now-started)/120000):0;
    temp+=(level-temp)*(1-Math.exp(-dt*3));
    speed+=((busy?2+level*2.6:1)-speed)*(1-Math.exp(-dt*(busy?.65:.48)));
    if(editor?.orbit&&Math.abs(editor.orbit.playbackRate-speed)>.015)
      editor.orbit.updatePlaybackRate(speed);
    if(editor?.fire||footer?.fire){
      phase+=dt*(42+temp*90);
      if(packed.length)decode(Math.floor(phase)%packed.length);
      const height=Math.round(31+temp*49);
      if(editor?.fire && (height!==lastHeight||!editor.fire.style.height)){
        editor.fire.style.height=height+'px';lastHeight=height;
      }
      drawFire(editor?.fire);drawFire(footer?.fire);
    }
    if(editor&&now-lastSample>950){
      const opacity=Math.min(.7,Math.max(0,(now-lastInput-60000)/540000)*.7);
      if(lastDust!==opacity||!editor.dust.style.opacity)editor.dust.style.opacity=opacity;
      lastDust=opacity;lastSample=now;
    }
    if(flashed&&now-flashed>115){arc(editor?.bolt,0,false);flashed=0;}
    for(const row of rows){
      if(now<row.next)continue;
      row.flash=!row.flash;arc(row.bolt,row.flash?.9:0,true);
      row.next=now+(row.flash?115:540+Math.random()*1350);
    }
    if(paper&&cssArt.length){
      eye=Math.min(1,Math.max(0,eye+dt*(busy?.83:-1.76)));
      const index=Math.round(eye*(cssArt.length-1));
      if(index!==previousArt||paper!==previousPaper){
        paper.style.setProperty('--jh-art',cssArt[index]);
        previousArt=index;previousPaper=paper;haloStep=-1;
      }
      const open=busy&&eye>=1;
      if(open!==paper.hasAttribute('data-jh-open'))paper.toggleAttribute('data-jh-open',open);
      if(open&&Math.floor(now/100)!==haloStep){
        haloStep=Math.floor(now/100);
        const size=71+Math.round(8*Math.sin(now*.002));
        paper.style.setProperty('--jh-rays','radial-gradient(closest-side,#850a1c17,#57061709 '+size+'%,transparent 99%)');
      }else if(!open&&paper.style.getPropertyValue('--jh-rays'))paper.style.removeProperty('--jh-rays');
    }
  }
  function input(ref){
    lastInput=flashed=performance.now();
    if(ref){arc(ref.bolt,.93,false);ref.dust.style.opacity=0;lastDust=0;}
  }
  return {tick,input,metrics,dispose(){
    dead=true;urls.forEach(url=>URL.revokeObjectURL(url));packed.length=0;
    tile.width=tile.height=1;
  }};
}
