// Copy buttons for local-run commands (keyboard, screen reader, no-JS safe).
(()=>{
"use strict";
const s=document.getElementById("copyStatus"),tm=new WeakMap();
async function cp(t){if(navigator.clipboard?.writeText){await navigator.clipboard.writeText(t);return true;}const a=Object.assign(document.createElement("textarea"),{value:t,readOnly:true});a.style.cssText="position:fixed;opacity:0";document.body.appendChild(a);a.select();let ok=false;try{ok=document.execCommand("copy");}catch{}a.remove();return ok;}
for(const b of document.querySelectorAll("#run-locally .copy-btn")){b.hidden=false;b.addEventListener("click",async()=>{const t=b.closest(".cmd-row")?.querySelector(".cmd-code code")?.textContent?.trim()||"";if(!t)return;let ok=false;try{ok=await cp(t);}catch{}clearTimeout(tm.get(b));b.textContent=ok?"Copied":"Select to copy";if(s){s.textContent="";s.textContent=ok?`Copied: ${t}`:"Select the command text to copy.";}tm.set(b,setTimeout(()=>{b.textContent="Copy";},1600));});}
})();
