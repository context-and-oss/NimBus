(()=>{
"use strict";
const d=document,s=d.getElementById("copyStatus"),m=new WeakMap();
const cp=async t=>{if(navigator.clipboard?.writeText){await navigator.clipboard.writeText(t);return 1;}const a=Object.assign(d.createElement("textarea"),{value:t,readOnly:1});a.style.cssText="position:fixed;opacity:0";d.body.append(a);a.select();let ok=0;try{ok=d.execCommand("copy");}catch{}a.remove();return ok;};
for(const b of d.querySelectorAll("#run-locally .copy-btn")){b.hidden=false;b.onclick=async()=>{const t=b.closest(".cmd-row")?.querySelector("code")?.textContent?.trim();if(!t)return;let ok=0;try{ok=await cp(t);}catch{}clearTimeout(m.get(b));b.textContent=ok?"Copied":"Select";if(s){s.textContent="";s.textContent=ok?`Copied: ${t}`:"Select to copy.";}m.set(b,setTimeout(()=>b.textContent="Copy",1600));};}
})();
