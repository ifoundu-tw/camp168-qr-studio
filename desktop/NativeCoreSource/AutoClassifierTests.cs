// Offline only. This entry point never constructs ProbeHost or connects Shell.
using System;
using System.Collections.Generic;
using System.Linq;
using Yue.DesktopCore;

internal static class AutoClassifierTests
{
    static int passed;
    static void Check(bool value,string name){if(!value)throw new Exception(name);passed++;}
    static void Reject(Action test,string name){bool rejected=false;try{test();}catch(ArgumentException){rejected=true;}catch(System.IO.InvalidDataException){rejected=true;}Check(rejected,name);}
    static AutoClassifier.Item Item(int id,string name,int x=20,int y=20)
    {return new AutoClassifier.Item{Id="id"+id,Name=name,Path=name,X=x,Y=y,HasPosition=true,FileSystem=true};}
    static AutoClassifier.Plan Build(IList<AutoClassifier.Item> items,IList<AutoClassifier.Area> work=null,
        IList<AutoClassifier.Area> existing=null,ISet<string> keep=null,int existingCount=0,int nextId=1,int title=32)
    {return AutoClassifier.Build(items,work??new[]{new AutoClassifier.Area{X=0,Y=0,Width=1920,Height=1080}},
        existing??new AutoClassifier.Area[0],keep??new HashSet<string>(),existingCount,nextId,76,80,title);}
    static bool Contains(AutoClassifier.Area a,int x,int y,int width,int height)
    {return x>=a.X&&y>=a.Y&&(long)x+width<=(long)a.X+a.Width&&(long)y+height<=(long)a.Y+a.Height;}
    static void Invariants(AutoClassifier.Plan plan,IList<AutoClassifier.Area> work,IList<AutoClassifier.Area> old,int title=32)
    {
        Check(plan.Groups.Count<=32,"group limit");Check(plan.Placements.Count==plan.Groups.Sum(g=>g.Members.Count),"member conservation");
        Check(plan.Skipped+plan.Placements.Count==plan.Eligible,"partial capacity count");
        Check(plan.Placements.Select(p=>p.Id).Distinct().Count()==plan.Placements.Count,"unique assignments");
        foreach(var group in plan.Groups)
        {
            Check(work.Any(a=>Contains(a,group.Bounds.X,group.Bounds.Y,group.Bounds.Width,group.Bounds.Height)),"frame inside work area");
            Check(!old.Any(a=>AutoClassifier.Intersects(a,group.Bounds)),"existing frame preserved");
            foreach(var other in plan.Groups.Where(g=>g.Id!=group.Id))Check(!AutoClassifier.Intersects(group.Bounds,other.Bounds),"frames disjoint");
            foreach(string id in group.Members)
            {
                var p=plan.Placements.Single(v=>v.Id==id);
                Check(p.X>=group.Bounds.X+25&&p.Y>=group.Bounds.Y+title&&
                    p.X+76<=group.Bounds.X+group.Bounds.Width-25&&p.Y+80<=group.Bounds.Y+group.Bounds.Height-3,"full icon cell fits padding 25");
            }
        }
    }
    static void InsertionAndLock()
    {
        var fixedItems=Enumerable.Range(0,100).Select(i=>Item(700+i,"photo"+i+".jpg",-1000,-1000)).ToList();
        var fixedWork=new[]{new AutoClassifier.Area{X=0,Y=0,Width=800,Height=600}};
        var fixedPlan=AutoClassifier.BuildFixed(fixedItems,fixedWork,new AutoClassifier.Area[0],new HashSet<string>(),0,1,76,80,32,17);
        Check(fixedPlan.Groups.Count==1&&fixedPlan.Groups[0].Members.Count==100&&fixedPlan.Classified==100,"fixed auto logical catalog retains overflow");
        Check(fixedPlan.Groups[0].Bounds.Width==320&&fixedPlan.Groups[0].Bounds.Height==280,"auto frame never grows with item count");
        Check(fixedPlan.Placements.Count==6&&fixedPlan.Skipped==0,"only fixed page has physical placements, overflow classified not skipped");
        Check(fixedPlan.Summary().Contains("100"),"auto summary counts logical members rather than visible page");
        var fixedBlocked=AutoClassifier.BuildFixed(fixedItems,new[]{new AutoClassifier.Area{Width=300,Height=280}},new AutoClassifier.Area[0],new HashSet<string>(),0,1,76,80,32,17);
        Check(fixedBlocked.Groups.Count==0&&fixedBlocked.Skipped==100,"no frame space does not resize or hard squeeze");
        var fixedLimited=AutoClassifier.BuildFixed(fixedItems,fixedWork,new AutoClassifier.Area[0],new HashSet<string>(),32,100,76,80,32,17);
        Check(fixedLimited.Groups.Count==0&&fixedLimited.Skipped==100,"fixed auto respects maximum frame count");
        var savedCatalog=new ProbeHost.SavedLayout{topology="same"};
        savedCatalog.groups.Add(new ProbeHost.SavedGroup{id=1,title="Saved",width=320,height=280,memberIds=new List<string>{"one","two","moved"}});
        savedCatalog.placements.AddRange(new[]{new ProbeHost.SavedPlacement{id="one",expectedX=10,expectedY=20,desiredX=500,desiredY=500},
            new ProbeHost.SavedPlacement{id="two",expectedX=90,expectedY=20,desiredX=900,desiredY=500},new ProbeHost.SavedPlacement{id="moved",expectedX=170,expectedY=20,desiredX=500,desiredY=580}});
        var physicalCatalog=new DesktopSnapshot{topologyFingerprint="same"};
        physicalCatalog.items.AddRange(new[]{new DesktopItem{id="one",hasPosition=true,screenX=10,screenY=20},new DesktopItem{id="two",hasPosition=true,screenX=90,screenY=20},new DesktopItem{id="moved",hasPosition=true,screenX=999,screenY=999}});
        Check(ProbeHost.StartupLogicalMembers(savedCatalog,physicalCatalog).SetEquals(new[]{"one","two"}),"startup retains off-frame logical members only with exact expected-coordinate evidence");
        physicalCatalog.topologyFingerprint="different";Check(ProbeHost.StartupLogicalMembers(savedCatalog,physicalCatalog).Count==0,"changed screen topology cannot inherit logical ownership");
        physicalCatalog.topologyFingerprint="same";physicalCatalog.items[1].hasPosition=false;
        Check(ProbeHost.StartupLogicalMembers(savedCatalog,physicalCatalog).SetEquals(new[]{"one"}),"unpositioned item cannot be reclaimed");
        savedCatalog.placements.Clear();Check(ProbeHost.StartupLogicalMembers(savedCatalog,physicalCatalog).Count==0,"legacy order without coordinate evidence uses physical membership only");
        // Own pagefile mapping only: exercise the actual native/host flag CAS
        // concurrently, without constructing a client or connecting Explorer.
        using(var mapping=System.IO.MemoryMappedFiles.MemoryMappedFile.CreateNew(null,4096))
        using(var view=mapping.CreateViewAccessor())
        {
            view.Write(12,79);
            var native=new System.Threading.Thread(()=>{for(int i=0;i<10000;i++){NativeCoreClient.UpdateMappedFlags(view,16,0);NativeCoreClient.UpdateMappedFlags(view,0,16);}NativeCoreClient.UpdateMappedFlags(view,16,0);});
            var host=new System.Threading.Thread(()=>{for(int i=0;i<10000;i++){NativeCoreClient.UpdateMappedFlags(view,32,0);NativeCoreClient.UpdateMappedFlags(view,0,32);}NativeCoreClient.UpdateMappedFlags(view,32,0);});
            native.Start();host.Start();native.Join();host.Join();
            Check(view.ReadInt32(12)==127,"concurrent lock and OLE flag CAS preserve pending and unrelated bits");
            NativeCoreClient.UpdateMappedFlags(view,0,32);Check(view.ReadInt32(12)==95,"unlock preserves active OLE and unrelated bits");
            NativeCoreClient.UpdateMappedFlags(view,0,8);Check(view.ReadInt32(12)==87,"clearing pending preserves native OLE flag");
        }
        var cells=new[]{Item(400,"A",25,42),Item(401,"B",101,42),Item(402,"C",25,122),Item(403,"D",101,122)};
        for(int i=0;i<cells.Length;i++)cells[i].ViewIndex=i;
        Check(AutoClassifier.InsertionSlot(new AutoClassifier.Item[0],25,42,76,80)==0,"empty frame insertion zero");
        Check(AutoClassifier.InsertionSlot(cells,0,0,76,80)==0,"before first icon");
        Check(AutoClassifier.InsertionSlot(cells,62,42,76,80)==0,"before midpoint stays before");
        Check(AutoClassifier.InsertionSlot(cells,63,42,76,80)==1,"at midpoint inserts after");
        Check(AutoClassifier.InsertionSlot(cells,999,121,76,80)==2,"upper row end before row threshold");
        Check(AutoClassifier.InsertionSlot(cells,0,122,76,80)==2,"row threshold chooses next row");
        Check(AutoClassifier.InsertionSlot(cells,999,999,76,80)==4,"after last icon");
        Check(AutoClassifier.InsertionSlot(cells.Reverse().ToArray(),0,122,76,80)==2,"input enumeration does not change marker slot");
        var negativeRows=new[]{Item(410,"N1",0,-101),Item(411,"N2",0,-20)};
        Check(AutoClassifier.InsertionSlot(negativeRows,999,-30,76,65)==1,"negative odd threshold floors lower row boundary");
        Check(AutoClassifier.InsertionSlot(negativeRows,999,-29,76,65)==2,"negative threshold equality chooses next row");
        Check(AutoClassifier.InsertionSlot(new[]{Item(412,"small",0,0)},19,0,39,41)==1,"marker uses raw odd Shell spacing");
        Reject(()=>AutoClassifier.InsertionSlot(cells,0,0,0,80),"invalid marker spacing rejected");
        Check(AutoClassifier.InsertBatch(new[]{"A","C","D"},new[]{"B"},0).SequenceEqual(new[]{"B","A","C","D"}),"B inserts before A");
        Check(AutoClassifier.InsertBatch(new[]{"A","D"},new[]{"B","C"},2).SequenceEqual(new[]{"A","D","B","C"}),"multi batch append keeps original relative order");
        Check(AutoClassifier.InsertBatch(new[]{"A","D"},new[]{"B","C"},1).SequenceEqual(new[]{"A","B","C","D"}),"slot uses remaining excluding whole batch");
        Reject(()=>AutoClassifier.InsertBatch(new[]{"A"},new[]{"B"},2),"invalid marker index not clamped");
        Reject(()=>AutoClassifier.InsertBatch(new[]{"A"},new[]{"A"},0),"duplicate batch member rejected");
        Check(AutoClassifier.PreserveOrder(new[]{"C","A","gone"},new[]{"A","B","C"}).SequenceEqual(new[]{"C","A","B"}),"persist order only retains actual membership");
        Check(AutoClassifier.ValidInsertion(1,1,4,4,2,new[]{"A","D"},new[]{"A","D"},true,true),"current marker accepted");
        Check(!AutoClassifier.ValidInsertion(2,1,4,4,2,new[]{"A","D"},new[]{"A","D"},true,true),"foreign marker target rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,2,4,2,new[]{"A","D"},new[]{"A","D"},true,true),"stale generation rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,5,5,2,new[]{"A","D"},new[]{"A","D"},true,true),"torn generation rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,4,4,3,new[]{"A","D"},new[]{"A","D"},true,true),"oversized marker rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,4,4,1,new[]{"D","A"},new[]{"A","D"},true,true),"changed remaining order rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,4,4,1,new[]{"A","D"},new[]{"A","D"},false,true),"changed frame bounds rejected");
        Check(!AutoClassifier.ValidInsertion(1,1,4,4,1,new[]{"A","D"},new[]{"A","D"},true,false),"changed remaining coordinates rejected");
        var bounds=new AutoClassifier.Area{X=100,Y=100,Width=126,Height=128};
        var work=new[]{new AutoClassifier.Area{X=0,Y=0,Width=800,Height=600}};
        Check(AutoClassifier.FitDrop(bounds,cells,work,new AutoClassifier.Area[0],76,80,32,true)==null,"locked frame rejects overflow without expansion");
        var roomy=new AutoClassifier.Area{X=100,Y=100,Width=202,Height=208};
        var fit=AutoClassifier.FitDrop(roomy,cells,work,new AutoClassifier.Area[0],76,80,32,true);
        Check(fit!=null&&fit.Bounds.X==100&&fit.Bounds.Y==100&&fit.Bounds.Width==202&&fit.Bounds.Height==208,"locked fitting drop preserves all frame geometry");
        var legacy=ProbeProgram.Json.Deserialize<ProbeHost.SavedLayout>("{\"schema\":1,\"groups\":[{\"id\":1,\"title\":\"舊框\",\"width\":320,\"height\":280}],\"placements\":[]}");
        ProbeHost.ValidateLayout(legacy);Check(!legacy.layoutLocked&&legacy.groups[0].memberIds.Count==0,"legacy layout unlocked with optional order");
        legacy.layoutLocked=true;legacy.groups[0].memberIds.AddRange(new[]{"C","A","B"});
        var saved=ProbeProgram.Json.Deserialize<ProbeHost.SavedLayout>(ProbeProgram.Json.Serialize(legacy));ProbeHost.ValidateLayout(saved);
        Check(saved.layoutLocked&&saved.groups[0].memberIds.SequenceEqual(new[]{"C","A","B"}),"lock and exact order survive persistence");
        saved.groups[0].memberIds.Add("C");Reject(()=>ProbeHost.ValidateLayout(saved),"duplicate saved sort ID rejected");
    }
    static int Main()
    {
        try
        {
            InsertionAndLock();
            string[][] extensions={new[]{"app.EXE","a.lnk","a.URL","a.msix","a.cmd"},new[]{"a.JPG","a.heic","a.WEBP","a.ai","a.psd","a.avif","a.svg"},
                new[]{"a.PDF","a.docx","a.xlsx","a.pptx","a.csv","a.json"},new[]{"a.MP4","a.mov","a.mkv","a.webm"},new[]{"a.FLAC","a.mp3","a.wav"}};
            int[] categories={0,2,3,4,5};
            for(int i=0;i<extensions.Length;i++)foreach(var name in extensions[i])Check(AutoClassifier.Category(Item(i,name))==categories[i],"extension "+name);
            var folder=Item(50,"folder.jpg");folder.Folder=true;Check(AutoClassifier.Category(folder)==1,"folder flag wins extension");
            folder.Link=true;Check(AutoClassifier.Category(folder)==0,"Shell link wins folder flag");
            Check(AutoClassifier.Category(Item(51,"archive.7z"))==6,"other archive");Check(AutoClassifier.Category(Item(52,"README"))==6,"extensionless");
            Check(AutoClassifier.NormalizeColor(null)=="#253b63","legacy missing color");
            Check(AutoClassifier.NormalizeColor("#AaBBcC")=="#aabbcc","normalized color");
            Check(AutoClassifier.ColorRef("#ff0000")==0x000000ff,"red COLORREF");Check(AutoClassifier.ColorRef("#0000ff")==0x00ff0000,"blue COLORREF");
            Check(AutoClassifier.ColorRef(null)==0x00633b25,"legacy COLORREF");
            Check(AutoClassifier.IconColumns(125,76)==0,"one pixel short of padded cell has no column");
            Check(AutoClassifier.IconColumns(126,76)==1,"exact padded cell has one column");
            Check(AutoClassifier.IconColumns(201,76)==1,"one pixel short of second padded cell");
            Check(AutoClassifier.IconColumns(202,76)==2,"exact two padded columns");
            Check(AutoClassifier.IconCapacity(125,280,76,80,32)==0,"narrow frames keep original positions");
            Check(AutoClassifier.IconCapacity(126,128,76,80,32)==1,"exact padded frame capacity");
            Check(AutoClassifier.IconCapacity(126,127,76,80,32)==0,"height capacity preserved");
            Check(AutoClassifier.IconColumns(110,1)==1,"minimum icon cell width respected");
            var reflowItems=Enumerable.Range(0,3).Select(i=>Item(100+i,"x"+i)).ToList();
            var reflowBounds=new AutoClassifier.Area{X=-300,Y=50,Width=202,Height=208};
            var reflow=AutoClassifier.Reflow(reflowBounds,reflowItems,76,80,32);
            Check(reflow.Count==3&&reflow[0].X==-275&&reflow[1].X==-199&&reflow[2].Y==172,"existing frame all-member reflow uses 25 padding");
            Check(AutoClassifier.Reflow(new AutoClassifier.Area{Width=201,Height=208},reflowItems,76,80,32)==null,"overflow frame never partially reflows");
            Check(AutoClassifier.Reflow(new AutoClassifier.Area{Width=125,Height=280},reflowItems,76,80,32)==null,"too narrow existing frame stays put");
            Check(reflowItems.All(i=>i.X==20&&i.Y==20),"reflow has no item mutations");
            var oldBatch=Enumerable.Range(0,4).Select(i=>Item(200+i,"batch"+i,20+i*76,20)).ToList();
            var afterBatch=Enumerable.Range(0,4).Select(i=>Item(200+i,"batch"+i,320+i*76,320)).ToList();
            foreach(var i in oldBatch)i.Selected=true;foreach(var i in afterBatch)i.Selected=true;
            Check(AutoClassifier.DropBatch(oldBatch,afterBatch,afterBatch[0].Id).Count==4,"multi selection includes all moved items");
            Check(AutoClassifier.DropBatch(oldBatch,oldBatch,oldBatch[0].Id).Count==0,"ctrl selection without actual move is no drop");
            afterBatch[1].X=oldBatch[1].X;afterBatch[1].Y=oldBatch[1].Y;
            afterBatch[2].X=oldBatch[2].X;afterBatch[2].Y=oldBatch[2].Y;
            afterBatch[3].X=oldBatch[3].X;afterBatch[3].Y=oldBatch[3].Y;
            Check(AutoClassifier.DropBatch(oldBatch,afterBatch,afterBatch[0].Id).Count==4,"OLE anchor-only movement keeps completed selected batch");
            afterBatch[3].Selected=false;oldBatch[3].Selected=false;
            Check(AutoClassifier.DropBatch(oldBatch,afterBatch,afterBatch[0].Id).Count==3,"unselected untouched icon stays outside batch");
            Check(AutoClassifier.DropBatch(oldBatch,afterBatch,"missing").Count==0,"invalid metadata source does not accept batch");
            var externalBefore=new[]{Item(300,"existing.txt",30,30)};
            var externalAfter=new[]{Item(300,"existing.txt",30,30),Item(301,"importA.jpg",125,142),Item(302,"importB.jpg",201,142),Item(303,"importC.jpg",277,142)};
            foreach(var i in externalAfter.Skip(1))i.Selected=true;
            Check(AutoClassifier.DropBatch(externalBefore,externalAfter,externalAfter[1].Id).Count==3,"Explorer external multi drop accepts all new selected IDs");
            Check(!AutoClassifier.DropBatch(externalBefore,externalAfter,externalAfter[1].Id).Contains(externalBefore[0].Id),"external drop preserves existing unselected icon");
            var cloud=Item(304,"cloud-sync.jpg",353,142);
            var withCloud=externalAfter.Concat(new[]{cloud}).ToArray();
            Check(AutoClassifier.DropBatch(externalBefore,withCloud,externalAfter[1].Id).Count==3,"unselected cloud sync new ID excluded");
            externalAfter[0].Selected=true;
            Check(AutoClassifier.DropBatch(externalBefore,new[]{externalAfter[0],cloud},externalAfter[0].Id).Count==0,"regular selection with unselected new ID is no drop");
            Check(AutoClassifier.DropBatch(externalAfter,externalAfter,externalAfter[1].Id).Count==0,"external drop processed baseline has no repeated movement");
            Check(externalAfter[1].X==125&&externalAfter[2].X==201,"external selection planning leaves user-drop baseline untouched");
            var dropBounds=new AutoClassifier.Area{X=100,Y=100,Width=126,Height=128};
            var dropWork=new[]{new AutoClassifier.Area{X=0,Y=0,Width=800,Height=600}};
            var expanded=AutoClassifier.FitDrop(dropBounds,reflowItems,dropWork,new AutoClassifier.Area[0],76,80,32);
            Check(expanded!=null&&expanded.Placements.Count==3,"batch auto expands frame to fit all");
            Check(expanded.Bounds.X==100&&expanded.Bounds.Y==100&&expanded.Bounds.Width>=126&&expanded.Bounds.Height>=128,"growth keeps frame anchor");
            Check(expanded.Bounds.X+expanded.Bounds.Width<=800&&expanded.Bounds.Y+expanded.Bounds.Height<=600,"growth stays inside work area");
            var bottomRight=new AutoClassifier.Area{X=674,Y=472,Width=126,Height=128};
            var shifted=AutoClassifier.FitDrop(bottomRight,reflowItems,dropWork,new AutoClassifier.Area[0],76,80,32);
            Check(shifted!=null&&shifted.Placements.Count==3,"bottom right frame accepts entire selected batch");
            Check(shifted.Bounds.X<674||shifted.Bounds.Y<472,"edge frame shifts left or up when needed");
            Check(Contains(dropWork[0],shifted.Bounds.X,shifted.Bounds.Y,shifted.Bounds.Width,shifted.Bounds.Height),"shifted frame wholly inside work area");
            Check(!AutoClassifier.Intersects(shifted.Bounds,new AutoClassifier.Area{X=0,Y=0,Width=100,Height=100}),"shift preserves distant obstacles");
            var blockedDrop=AutoClassifier.FitDrop(dropBounds,reflowItems,dropWork,
                new[]{new AutoClassifier.Area{X=226,Y=100,Width=574,Height=500},new AutoClassifier.Area{X=100,Y=228,Width=126,Height=372}},76,80,32);
            Check(blockedDrop==null,"all or none batch rejects blocked growth");
            Check(AutoClassifier.FitDrop(dropBounds,reflowItems,new[]{new AutoClassifier.Area{X=100,Y=100,Width=126,Height=128}},new AutoClassifier.Area[0],76,80,32)==null,"physical limit rejects entire batch");
            Check(AutoClassifier.FitDrop(dropBounds,new[]{reflowItems[0]},dropWork,
                new[]{new AutoClassifier.Area{X=120,Y=120,Width=76,Height=80}},76,80,32)==null,"external icon obstacle never absorbed");
            var negativeDrop=AutoClassifier.FitDrop(new AutoClassifier.Area{X=-600,Y=-200,Width=126,Height=128},reflowItems,
                new[]{new AutoClassifier.Area{X=-800,Y=-300,Width=800,Height=600}},new AutoClassifier.Area[0],76,80,64);
            Check(negativeDrop!=null&&negativeDrop.Placements.All(p=>p.X>=-575&&p.Y>=-126),"negative monitor and DPI drop geometry");
            Check(AutoClassifier.BackgroundAlpha(.8)==204,"default 80 percent native alpha");
            Check(AutoClassifier.BackgroundAlpha(.1)==26,"minimum alpha rounds away from zero");
            Check(AutoClassifier.BackgroundAlpha(1)==255,"full opacity alpha");
            foreach(var opacity in new[]{Double.NaN,Double.PositiveInfinity,Double.NegativeInfinity,0,.099,1.001})
                Reject(()=>AutoClassifier.ValidateOpacity(opacity),"reject invalid opacity");
            foreach(var color in new[]{"red","#12345","#gg0000","#11223344"," #112233"})Reject(()=>AutoClassifier.NormalizeColor(color),"reject malformed color");
            var legacy=ProbeProgram.Json.Deserialize<ProbeHost.SavedLayout>("{\"schema\":1,\"groups\":[{\"id\":1,\"title\":\"舊框\",\"x\":0,\"y\":0,\"width\":320,\"height\":280}],\"placements\":[]}");
            ProbeHost.ValidateLayout(legacy);Check(legacy.groups[0].color=="#253b63","legacy saved layout migration");
            Check(legacy.groups[0].opacity==.8,"legacy missing opacity defaults to semi transparent");
            legacy.groups[0].color="#AABBCC";ProbeHost.ValidateLayout(legacy);
            legacy.groups[0].opacity=.35;
            var roundtrip=ProbeProgram.Json.Deserialize<ProbeHost.SavedLayout>(ProbeProgram.Json.Serialize(legacy));
            Check(roundtrip.groups[0].color=="#aabbcc","color persistence");
            Check(roundtrip.groups[0].opacity==.35,"opacity persistence");
            foreach(var opacity in new[]{0.0,.09,1.1,Double.NaN})
            {roundtrip.groups[0].opacity=opacity;Reject(()=>ProbeHost.ValidateLayout(roundtrip),"invalid saved opacity rejected");}
            var items=new List<AutoClassifier.Item>{Item(1,"app.lnk"),Item(2,"folder"),Item(3,"a.heic"),Item(4,"a.pdf"),Item(5,"a.mp4"),Item(6,"a.flac"),Item(7,"a.zip")};items[1].Folder=true;
            var system=Item(8,"資源回收筒");system.FileSystem=false;items.Add(system);
            var manual=Item(9,"manual.jpg",250,250);items.Add(manual);var noPosition=Item(10,"unknown.txt");noPosition.HasPosition=false;items.Add(noPosition);
            var work=new[]{new AutoClassifier.Area{X=0,Y=0,Width=1920,Height=1080}};
            var old=new[]{new AutoClassifier.Area{X=220,Y=200,Width=280,Height=280}};
            var plan=Build(items,work,old,new HashSet<string>{manual.Id},1,21);
            Check(plan.Placements.Count==7&&plan.Groups.Count==7,"seven categories");Check(plan.Kept==1&&plan.Unsupported==2,"protected and system kept");
            Check(plan.Groups.All(g=>g.Id>=21),"new group IDs");Check(plan.Summary().Contains("2 個"),"system count summary");
            Check(items[0].X==20&&items[0].Y==20&&old[0].X==220,"planner no input mutation");Invariants(plan,work,old);
            var tiny=new[]{new AutoClassifier.Area{X=0,Y=0,Width=170,Height=160}};
            var partial=Build(Enumerable.Range(0,30).Select(i=>Item(i,"a"+i+".jpg",-1000,-1000)).ToList(),tiny);
            Check(partial.Placements.Count>0&&partial.Skipped>0,"partial capacity no overflow");Invariants(partial,tiny,new AutoClassifier.Area[0]);
            var exact=Build(new[]{Item(90,"single.jpg",-1000,-1000)},new[]{new AutoClassifier.Area{X=0,Y=0,Width=150,Height=152}});
            Check(exact.Placements.Count==1&&exact.Groups[0].Bounds.Width==126,"planner exact one cell padded width");
            Check(exact.Placements[0].X-exact.Groups[0].Bounds.X==25,"planner left padding exactly 25");
            Check(exact.Groups[0].Bounds.X+exact.Groups[0].Bounds.Width-exact.Placements[0].X-76==25,"planner right padding exactly 25");
            var tooNarrow=Build(new[]{Item(91,"single.jpg",-1000,-1000)},new[]{new AutoClassifier.Area{X=0,Y=0,Width=149,Height=152}});
            Check(tooNarrow.Placements.Count==0&&tooNarrow.Skipped==1,"planner too narrow does not squeeze icon");
            var full=Build(items,work,old,null,32,100);Check(full.Groups.Count==0&&full.Skipped==full.Eligible,"maximum groups preserves items");
            var blocked=Build(items,new[]{new AutoClassifier.Area{X=0,Y=0,Width=80,Height=80}});
            Check(blocked.Placements.Count==0&&blocked.Skipped==blocked.Eligible,"no space");
            var monitors=new[]{new AutoClassifier.Area{X=-1920,Y=-120,Width=1920,Height=1080},new AutoClassifier.Area{X=0,Y=0,Width=1920,Height=1040}};
            var many=Enumerable.Range(0,250).Select(i=>Item(i,"photo"+i+".webp",20+(i%6)*76,30+(i/6)*80)).ToList();
            var large=Build(many,monitors,title:64);Check(large.Placements.Count>0,"multi monitor high DPI");Invariants(large,monitors,new AutoClassifier.Area[0],64);
            var mirror=new[]{work[0],work[0]};var mirrored=Build(items,mirror);Invariants(mirrored,mirror,new AutoClassifier.Area[0]);
            var giantWork=new[]{new AutoClassifier.Area{X=0,Y=0,Width=7680,Height=4320}};
            var maximum=Build(Enumerable.Range(0,2048).Select(i=>Item(i,"photo"+i+".jpg",-80000,-80000)).ToList(),giantWork);
            Check(maximum.Placements.Count==2048,"2048 items supported when capacity exists");Invariants(maximum,giantWork,new AutoClassifier.Area[0]);
            Reject(()=>Build(new[]{Item(1,"x"),Item(1,"y")}),"duplicate IDs");
            Reject(()=>Build(Enumerable.Range(0,2049).Select(i=>Item(i,"x")).ToList()),"2048 item cap");
            Reject(()=>Build(items,existingCount:33),"32 frame cap");Reject(()=>Build(items,nextId:Int32.MaxValue),"ID exhaustion");
            Console.WriteLine("{\"ok\":true,\"tests\":"+passed+",\"shellConnected\":false,\"desktopMutated\":false}");return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
    }
}
