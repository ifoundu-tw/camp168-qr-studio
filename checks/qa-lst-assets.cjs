'use strict';
const test=require('node:test'),assert=require('node:assert/strict'),fs=require('node:fs'),path=require('node:path'),os=require('node:os'),crypto=require('node:crypto');
const {execFileSync,spawnSync}=require('node:child_process');
const hash=bytes=>crypto.createHash('sha256').update(bytes).digest('hex');
const magic=Buffer.from('STUDIO.LST.INDEX.1');
const fixture=String.raw`
using System;using System.IO;using System.Reflection;
internal static class Program{
 internal static Assembly Host=Assembly.GetExecutingAssembly();
 private static int Main(string[] args){try{
  var first=LstEmbeddedAssets.Prepare(args[0]);var next=LstEmbeddedAssets.Prepare(args[0]);
  if(first.EnginePath!=next.EnginePath || first.BundleRoot!=first.EngineDirectory || !File.Exists(first.FrontendPath))throw new Exception();
  Console.WriteLine(first.EnginePath);return 0;
 }catch(Exception error){Console.Error.WriteLine(error.GetType().Name);return 1;}}
}`;

test('bundled LST assets extract from the single EXE and reject damaged containers',{timeout:20000},t=>{
 const temp=fs.mkdtempSync(path.join(__dirname,'.lst-assets-'));
 t.after(()=>{assert.equal(path.dirname(fs.realpathSync(temp)),fs.realpathSync(__dirname));assert.match(path.basename(temp),/^\.lst-assets-/);fs.rmSync(temp,{recursive:true,force:true,maxRetries:3});});
 const engine=Buffer.from('fixture-native-engine-no-entry-point'),frontend=Buffer.from('{"format":1,"fixture":true}');
 const manifest={schema:1,bundleVersion:'v2.5.0',engineSha256:hash(engine),frontendSha256:hash(frontend)};
 const source=path.join(temp,'fixture.cs'),manifestPath=path.join(temp,'bundle.json'),exe=path.join(temp,'fixture.exe');
 const engineSource=path.join(temp,'engine.bin'),frontendSource=path.join(temp,'frontend.json');
 fs.writeFileSync(engineSource,engine);fs.writeFileSync(frontendSource,frontend);
 fs.writeFileSync(source,fixture);fs.writeFileSync(manifestPath,JSON.stringify(manifest));
 execFileSync(path.join(process.env.WINDIR,'Microsoft.NET/Framework64/v4.0.30319/csc.exe'),['/nologo','/target:exe','/platform:x64','/r:System.dll,System.Core.dll,System.Web.Extensions.dll','/out:'+exe,'/resource:'+manifestPath+',lst.bundle.json','/resource:'+engineSource+',lst.engine.exe','/resource:'+frontendSource+',lst.frontend-update.json',source,path.resolve(__dirname,'../desktop/LstEmbeddedAssets.cs')],{windowsHide:true});
 const shell=fs.readFileSync(exe),prefix=buffer=>{const length=Buffer.alloc(4);length.writeInt32LE(buffer.length);return Buffer.concat([length,buffer]);};
 const indexScript=path.join(temp,'write-index.ps1');
 fs.writeFileSync(indexScript,`param([string]$Build,[string]$Output)\n$ErrorActionPreference='Stop'\n$tokens=$null;$errors=$null\n$ast=[Management.Automation.Language.Parser]::ParseFile($Build,[ref]$tokens,[ref]$errors)\n$function=$ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Add-LstResourceIndex'},$true)\nif(-not $function){throw 'Builder index function missing.'}\n. ([ScriptBlock]::Create($function.Extent.Text))\nAdd-LstResourceIndex $Output\n`);
 execFileSync('pwsh.exe',['-NoProfile','-NonInteractive','-File',indexScript,path.resolve(__dirname,'../desktop/build.ps1'),exe],{windowsHide:true,timeout:6000});
 const writerResult=spawnSync(exe,[path.join(temp,'pe-resource-profile')],{encoding:'utf8',windowsHide:true,timeout:5000});
 assert.equal(writerResult.status,0,'Build-time PE resource index did not produce usable embedded assets: '+writerResult.stderr);
 const engineOffset=shell.length+4,frontendOffset=shell.length+4+engine.length+4;
 const index={schema:1,engine:{offset:engineOffset,length:engine.length},frontend:{offset:frontendOffset,length:frontend.length}};
 function container(indexValue=index){const bytes=Buffer.from(JSON.stringify(indexValue)),length=Buffer.alloc(4);length.writeInt32LE(bytes.length);return Buffer.concat([shell,prefix(engine),prefix(frontend),bytes,length,magic]);}
 function run(profile){return spawnSync(exe,[profile],{encoding:'utf8',windowsHide:true,timeout:5000});}
 const good=container();fs.writeFileSync(exe,good);
 const profile=path.join(temp,'profile'),okay=run(profile);assert.equal(okay.status,0,okay.stderr);
 const prepared=okay.stdout.trim();assert.deepEqual(fs.readFileSync(prepared),engine);
 assert.deepEqual(fs.readFileSync(path.join(path.dirname(prepared),'frontend-update.json')),frontend);
 assert.equal(fs.readdirSync(path.dirname(prepared)).length,2,'Temporary copies remain');
 fs.writeFileSync(prepared,'corrupted');assert.equal(run(profile).status,1,'Prepared binary tampering accepted');
 const corrupt=Buffer.from(good);corrupt[engineOffset]^=1;fs.writeFileSync(exe,corrupt);
 assert.equal(run(path.join(temp,'changed-resource')).status,1,'Container resource tampering accepted');
 fs.writeFileSync(exe,container({...index,engine:{offset:good.length+10,length:engine.length}}));
 assert.equal(run(path.join(temp,'outside-resource')).status,1,'Out-of-bounds entry accepted');
 fs.writeFileSync(exe,good.subarray(0,good.length-1));assert.equal(run(path.join(temp,'truncated')).status,1,'Truncated footer accepted');
});
