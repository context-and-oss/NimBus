# `site-next/` — Next NimBus website (unpublished staging)

This folder holds the Control Room website base while the new sections are built.
GitHub Pages publishes `site/` only; `site-next/` is tested on pull requests and never deployed.
This folder disappears when the final switch PR replaces `site/`.

## Preview locally

From the repository root, serve `site-next/` at `/NimBus/` (matching GitHub Pages so `404.html` works at any depth):

```bash
node -e "const h=require('http'),f=require('fs'),p=require('path'),m={'.html':'text/html','.css':'text/css','.js':'text/javascript','.svg':'image/svg+xml'};h.createServer((q,r)=>{const u=q.url.split('?')[0],k=u.startsWith('/NimBus/')?u.slice(8)||'index.html':null,a=k&&p.resolve('site-next',k);if(a&&a.startsWith(p.resolve('site-next'))&&f.existsSync(a)&&f.statSync(a).isFile()){r.writeHead(200,{'content-type':m[p.extname(a)]||'application/octet-stream'});f.createReadStream(a).pipe(r)}else{r.writeHead(404,{'content-type':'text/html'});f.createReadStream('site-next/404.html').pipe(r)}}).listen(4173,()=>console.log('http://127.0.0.1:4173/NimBus/'))"
```
