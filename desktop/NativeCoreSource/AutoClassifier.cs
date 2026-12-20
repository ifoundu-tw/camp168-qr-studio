// Pure layout/classification planner. No Shell, filesystem mutations or HWNDs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Yue.DesktopCore
{
    internal static class AutoClassifier
    {
        internal const string DefaultColor="#253b63";
        internal const double DefaultOpacity=.8;
        internal const int HorizontalPadding=25;
        internal static int IconColumns(int width,int spacingX)
        {return Math.Max(0,(width-HorizontalPadding*2)/Math.Max(60,spacingX));}
        internal static int IconCapacity(int width,int height,int spacingX,int spacingY,int titleHeight)
        {return IconColumns(width,spacingX)*Math.Max(0,(height-titleHeight-16)/Math.Max(65,spacingY));}
        internal static double ValidateOpacity(double value)
        {
            if(Double.IsNaN(value)||Double.IsInfinity(value)||value<.1||value>1)
                throw new InvalidDataException("分類框不透明度請設定為 10% 到 100%。");
            return value;
        }
        internal static int BackgroundAlpha(double value)
        {return Math.Max(26,(int)Math.Round(ValidateOpacity(value)*255,MidpointRounding.AwayFromZero));}
        internal sealed class Area
        {
            public int X,Y,Width,Height;
            internal Area Copy(){return new Area{X=X,Y=Y,Width=Width,Height=Height};}
        }
        internal sealed class Item
        {
            public string Id,Name,Path;
            public int X,Y,ViewIndex;
            public bool HasPosition,FileSystem,Folder,Link,Selected,ViewHidden;
        }
        internal sealed class PlannedGroup
        {
            public int Id;public string Title,Color=DefaultColor;public Area Bounds;
            public List<string> Members=new List<string>();
        }
        internal sealed class Placement {public string Id;public int X,Y;}
        internal sealed class ReflowPlan {public Area Bounds;public List<Placement> Placements;}
        internal static List<Item> VisualOrder(IEnumerable<Item> items)
        {return items.OrderBy(i=>i.Y).ThenBy(i=>i.X).ThenBy(i=>i.ViewIndex).ToList();}
        // Shared contract with native insertion_geometry: exact-Y rows, row
        // center midpoints, then the horizontal midpoint of each real icon cell.
        internal static int InsertionSlot(IList<Item> remaining,int x,int y,int spacingX,int spacingY)
        {
            if(remaining==null)throw new ArgumentNullException("remaining");
            var ordered=VisualOrder(remaining);if(ordered.Count==0)return 0;
            if(spacingX<=0||spacingY<=0)throw new InvalidDataException("桌面圖示間距已變更，請重新拖放。");
            int sx=spacingX,sy=spacingY,start=0;
            while(start<ordered.Count)
            {
                int end=start+1;while(end<ordered.Count&&ordered[end].Y==ordered[start].Y)end++;
                long sum=end==ordered.Count?0:(long)ordered[start].Y+ordered[end].Y+2*(sy/2);
                long threshold=sum>=0?sum/2:-((-sum+1)/2);
                if(end==ordered.Count||(long)y<threshold)
                {
                    for(int i=start;i<end;i++)if((long)x<(long)ordered[i].X+sx/2)return i;
                    return end;
                }
                start=end;
            }
            return ordered.Count;
        }
        internal static List<string> PreserveOrder(IEnumerable<string> preferred,IEnumerable<string> actual)
        {
            var available=new HashSet<string>(actual,StringComparer.Ordinal);var result=new List<string>();
            foreach(string id in preferred??Enumerable.Empty<string>())if(available.Remove(id))result.Add(id);
            foreach(string id in actual)if(available.Remove(id))result.Add(id);
            return result;
        }
        internal static List<string> InsertBatch(IList<string> remaining,IList<string> batch,int index)
        {
            if(remaining==null||batch==null)throw new ArgumentNullException();
            if(index<0||index>remaining.Count||remaining.Concat(batch).Any(String.IsNullOrEmpty)||
                remaining.Concat(batch).Distinct(StringComparer.Ordinal).Count()!=remaining.Count+batch.Count)
                throw new InvalidDataException("插入位置或分類成員已變更，請重新拖放。");
            var result=new List<string>(remaining);result.InsertRange(index,batch);return result;
        }
        internal static bool ValidInsertion(int target,int expectedTarget,int sequence,int expectedSequence,int index,
            IList<string> nativeOrder,IList<string> remaining,bool sameBounds,bool samePositions)
        {return target>0&&target==expectedTarget&&sequence!=0&&(sequence&1)==0&&sequence==expectedSequence&&
            nativeOrder!=null&&remaining!=null&&index>=0&&index<=remaining.Count&&sameBounds&&samePositions&&nativeOrder.SequenceEqual(remaining);}
        internal static List<string> DropBatch(IList<Item> before,IList<Item> after,string sourceId)
        {
            if(before==null||after==null)throw new ArgumentNullException();
            var old=before.ToDictionary(i=>i.Id,StringComparer.Ordinal);
            var source=after.FirstOrDefault(i=>i.Id==sourceId&&i.HasPosition);
            if(source==null)return new List<string>();
            var ids=new HashSet<string>(source.Selected?after.Where(i=>i.Selected).Select(i=>i.Id):
                before.Where(i=>i.Selected).Select(i=>i.Id),StringComparer.Ordinal);
            if(!ids.Contains(sourceId))ids=new HashSet<string>(new[]{sourceId},StringComparer.Ordinal);
            var batch=after.Where(i=>i.HasPosition&&ids.Contains(i.Id)).ToList();
            if(!batch.Any(i=>!old.ContainsKey(i.Id)||i.X!=old[i.Id].X||i.Y!=old[i.Id].Y))return new List<string>();
            return batch.Select(i=>i.Id).ToList();
        }
        // An existing frame is reflowed as a whole. A short frame never accepts
        // a partial prefix, since that could overlap members left in place.
        internal static List<Placement> Reflow(Area bounds,IList<Item> members,int spacingX,int spacingY,int titleHeight)
        {
            if(bounds==null||members==null)throw new ArgumentNullException();
            if(members.Any(i=>i==null||String.IsNullOrEmpty(i.Id))||members.Select(i=>i.Id).Distinct(StringComparer.Ordinal).Count()!=members.Count)
                throw new InvalidDataException("分類框成員識別資料不正確。");
            int sx=Math.Max(60,spacingX),sy=Math.Max(65,spacingY),columns=IconColumns(bounds.Width,spacingX);
            if(members.Count>IconCapacity(bounds.Width,bounds.Height,sx,sy,titleHeight))return null;
            var result=new List<Placement>();
            for(int i=0;i<members.Count;i++)result.Add(new Placement{Id=members[i].Id,
                X=bounds.X+HorizontalPadding+(i%columns)*sx,Y=bounds.Y+titleHeight+10+(i/columns)*sy});
            return result;
        }
        internal static ReflowPlan FitDrop(Area bounds,IList<Item> members,IList<Area> workAreas,IList<Area> obstacles,
            int spacingX,int spacingY,int titleHeight,bool layoutLocked=false)
        {
            if(bounds==null||members==null||workAreas==null||obstacles==null)throw new ArgumentNullException();
            int sx=Math.Max(60,spacingX),sy=Math.Max(65,spacingY);Area chosen=null;long best=Int64.MaxValue,bestMove=Int64.MaxValue;bool bestStationary=false;
            if(layoutLocked)
            {
                if(obstacles.Any(a=>Intersects(a,bounds)))return null;
                var fixedPositions=Reflow(bounds,members,sx,sy,titleHeight);
                return fixedPositions==null?null:new ReflowPlan{Bounds=bounds.Copy(),Placements=fixedPositions};
            }
            foreach(var work in workAreas)
            {
                if(bounds.X<work.X||bounds.Y<work.Y||bounds.X+(long)bounds.Width>work.X+(long)work.Width||
                    bounds.Y+(long)bounds.Height>work.Y+(long)work.Height)continue;
                int maxWidth=work.Width,maxHeight=work.Height;
                for(int columns=Math.Max(1,IconColumns(bounds.Width,sx));columns<=IconColumns(maxWidth,sx);columns++)
                {
                    int rows=(members.Count+columns-1)/columns;
                    var candidate=new Area{X=bounds.X,Y=bounds.Y,Width=Math.Max(bounds.Width,columns*sx+HorizontalPadding*2),
                        Height=Math.Max(bounds.Height,rows*sy+titleHeight+16)};
                    if(candidate.Width>maxWidth||candidate.Height>maxHeight)continue;
                    candidate.X=Math.Min(bounds.X,work.X+work.Width-candidate.Width);
                    candidate.Y=Math.Min(bounds.Y,work.Y+work.Height-candidate.Height);
                    long size=(long)candidate.Width*candidate.Height;
                    long movement=Math.Abs((long)candidate.X-bounds.X)+Math.Abs((long)candidate.Y-bounds.Y);
                    bool stationary=movement==0;
                    if(chosen!=null&&((bestStationary&&!stationary)||(bestStationary==stationary&&(size>best||(size==best&&movement>=bestMove)))))continue;
                    if(obstacles.Any(a=>Intersects(a,candidate)))continue;
                    chosen=candidate;best=size;bestMove=movement;bestStationary=stationary;
                }
            }
            if(chosen==null)return null;
            return new ReflowPlan{Bounds=chosen,Placements=Reflow(chosen,members,sx,sy,titleHeight)};
        }
        internal sealed class Plan
        {
            public List<PlannedGroup> Groups=new List<PlannedGroup>();
            public List<Placement> Placements=new List<Placement>();
            public int Eligible,Kept,Unsupported,Skipped;
            public int Classified {get{return Groups.Sum(g=>g.Members.Count);}}
            public string Summary()
            {
                if(Eligible==0)return "沒有尚未分類的檔案圖示；已保留現有分類 "+Kept+" 個圖示，略過系統或無法定位圖示 "+Unsupported+" 個。";
                return "自動分類完成：已分類 "+Classified+" 個圖示，新增 "+Groups.Count+" 個分類框。"+
                    (Skipped>0?" 空間或框數不足，另有 "+Skipped+" 個圖示維持原位。":"")+
                    (Kept>0?" 已保留原有分類 "+Kept+" 個圖示。":"")+
                    (Unsupported>0?" 略過系統或無法定位圖示 "+Unsupported+" 個。":"");
            }
        }
        static readonly string[] Titles={"程式捷徑","資料夾","圖片","文件","影片","音樂","其他"};
        static readonly HashSet<string> Programs=Extensions("lnk url website appref-ms exe msi msix appx bat cmd com ps1");
        static readonly HashSet<string> Images=Extensions("jpg jpeg jpe png gif bmp dib tif tiff webp heic heif avif svg ico ai psd psb eps raw cr2 cr3 nef arw dng raf orf rw2");
        static readonly HashSet<string> Documents=Extensions("txt rtf doc docx docm odt pdf xls xlsx xlsm ods ppt pptx pptm odp csv tsv md markdown json xml yaml yml html htm log ini");
        static readonly HashSet<string> Videos=Extensions("mp4 m4v mov avi mkv webm wmv flv mpg mpeg mts m2ts 3gp ts vob");
        static readonly HashSet<string> Music=Extensions("mp3 wav flac aac m4a ogg opus wma aiff aif mid midi alac");
        static HashSet<string> Extensions(string text){return new HashSet<string>(text.Split(' ').Select(s=>"."+s),StringComparer.OrdinalIgnoreCase);}
        internal static int Category(Item item)
        {
            if(item==null)throw new ArgumentNullException("item");
            if(item.Link)return 0;
            if(item.Folder)return 1;
            string extension="";
            try{extension=System.IO.Path.GetExtension(item.Path??item.Name??"");}catch(ArgumentException){}
            if(Programs.Contains(extension))return 0;
            if(Images.Contains(extension))return 2;
            if(Documents.Contains(extension))return 3;
            if(Videos.Contains(extension))return 4;
            if(Music.Contains(extension))return 5;
            return 6;
        }
        internal static string NormalizeColor(string value)
        {
            if(String.IsNullOrEmpty(value))return DefaultColor;
            if(value.Length!=7||value[0]!='#'||value.Skip(1).Any(c=>!Uri.IsHexDigit(c)))
                throw new InvalidDataException("分類框顏色請使用 #RRGGBB 格式。");
            return value.ToLowerInvariant();
        }
        internal static uint ColorRef(string value)
        {
            uint rgb=UInt32.Parse(NormalizeColor(value).Substring(1),NumberStyles.HexNumber,CultureInfo.InvariantCulture);
            return ((rgb&255)<<16)|(rgb&0xff00)|((rgb>>16)&255);
        }
        internal static bool Intersects(Area a,Area b)
        {return (long)a.X+a.Width>b.X&&(long)b.X+b.Width>a.X&&(long)a.Y+a.Height>b.Y&&(long)b.Y+b.Height>a.Y;}
        static Area Inflate(Area a,int gap)
        {return new Area{X=a.X-gap,Y=a.Y-gap,Width=a.Width+gap*2,Height=a.Height+gap*2};}
        static void Subtract(List<Area> free,Area obstacle)
        {
            for(int i=free.Count-1;i>=0;i--)
            {
                Area a=free[i];if(!Intersects(a,obstacle))continue;
                int x=Math.Max(a.X,obstacle.X),y=Math.Max(a.Y,obstacle.Y);
                int right=(int)Math.Min((long)a.X+a.Width,(long)obstacle.X+obstacle.Width);
                int bottom=(int)Math.Min((long)a.Y+a.Height,(long)obstacle.Y+obstacle.Height);
                free.RemoveAt(i);
                Add(free,a.X,a.Y,x-a.X,a.Height);Add(free,right,a.Y,a.X+a.Width-right,a.Height);
                Add(free,x,a.Y,right-x,y-a.Y);Add(free,x,bottom,right-x,a.Y+a.Height-bottom);
            }
        }
        static void Add(List<Area> areas,int x,int y,int width,int height)
        {if(width>0&&height>0)areas.Add(new Area{X=x,Y=y,Width=width,Height=height});}
        internal static Plan BuildFixed(IList<Item> items,IList<Area> workAreas,IList<Area> existing,
            ISet<string> protectedIds,int existingCount,int nextId,int spacingX,int spacingY,int titleHeight,int scrollbarWidth)
        {
            // Reuse the established validation without mutating any input.
            Build(items,workAreas,existing,protectedIds,existingCount,nextId,spacingX,spacingY,titleHeight);
            var plan=new Plan();var free=new List<Area>();int sx=Math.Max(60,spacingX),sy=Math.Max(65,spacingY);
            foreach(var area in workAreas)Add(free,area.X+12,area.Y+12,area.Width-24,area.Height-24);
            foreach(var area in existing)Subtract(free,Inflate(area,8));
            foreach(var item in items.Where(i=>i.HasPosition&&!i.ViewHidden))Subtract(free,Inflate(new Area{X=item.X,Y=item.Y,Width=sx,Height=sy},2));
            var candidates=new List<Item>();
            foreach(var item in items)
            {
                if(protectedIds.Contains(item.Id)){plan.Kept++;continue;}
                if(!item.FileSystem||!item.HasPosition||item.ViewHidden){plan.Unsupported++;continue;}
                candidates.Add(item);plan.Eligible++;
            }
            for(int category=0;category<Titles.Length&&existingCount+plan.Groups.Count<32;category++)
            {
                var bucket=candidates.Where(i=>Category(i)==category).OrderBy(i=>i.Name??i.Path??i.Id,StringComparer.OrdinalIgnoreCase).ThenBy(i=>i.Id,StringComparer.Ordinal).ToList();
                if(bucket.Count==0)continue;
                var area=free.Where(a=>a.Width>=320&&a.Height>=280).OrderBy(a=>a.Y).ThenBy(a=>a.X).FirstOrDefault();if(area==null)break;
                var bounds=new Area{X=area.X,Y=area.Y,Width=320,Height=280};
                var group=new PlannedGroup{Id=nextId+plan.Groups.Count,Title=Titles[category],Bounds=bounds,Members=bucket.Select(i=>i.Id).ToList()};
                var viewport=FixedViewport.Build(new FixedViewport.Bounds{X=bounds.X,Y=bounds.Y,Width=320,Height=280},group.Members,0,spacingX,spacingY,titleHeight,scrollbarWidth);
                plan.Groups.Add(group);plan.Placements.AddRange(viewport.Visible.Select(c=>new Placement{Id=c.Id,X=c.X,Y=c.Y}));Subtract(free,Inflate(bounds,8));
            }
            plan.Skipped=plan.Eligible-plan.Classified;return plan;
        }
        internal static Plan Build(IList<Item> items,IList<Area> workAreas,IList<Area> existing,
            ISet<string> protectedIds,int existingCount,int nextId,int spacingX,int spacingY,int titleHeight)
        {
            if(items==null||workAreas==null||existing==null||protectedIds==null)throw new ArgumentNullException();
            if(items.Count>2048||existingCount<0||existingCount>32||nextId<1||nextId>Int32.MaxValue-32)
                throw new InvalidDataException("桌面圖示或分類框已超出支援數量。");
            if(workAreas.Count<1||workAreas.Count>32||workAreas.Any(a=>a==null||a.Width<1||a.Height<1||
                a.Width>100000||a.Height>100000||Math.Abs((long)a.X)>100000||Math.Abs((long)a.Y)>100000))
                throw new InvalidDataException("螢幕工作區資料不正確。");
            if(items.Any(i=>i==null||String.IsNullOrEmpty(i.Id)||Math.Abs((long)i.X)>100000||Math.Abs((long)i.Y)>100000)||
                items.Select(i=>i.Id).Distinct(StringComparer.Ordinal).Count()!=items.Count)
                throw new InvalidDataException("桌面圖示識別資料不正確。");
            if(existing.Any(a=>a==null||a.Width<1||a.Height<1||a.Width>100000||a.Height>100000||
                Math.Abs((long)a.X)>100000||Math.Abs((long)a.Y)>100000))throw new InvalidDataException("現有分類框範圍不正確。");
            int sx=Math.Max(60,spacingX),sy=Math.Max(65,spacingY),th=Math.Max(32,titleHeight);
            if(sx>4096||sy>4096||th>1024)throw new InvalidDataException("桌面圖示間距不正確。");
            var plan=new Plan();var free=new List<Area>();
            foreach(var area in workAreas)Add(free,area.X+12,area.Y+12,area.Width-24,area.Height-24);
            foreach(var area in existing)Subtract(free,Inflate(area,8));
            // Existing icon cells are obstacles too. This prevents a newly
            // drawn box from accidentally absorbing a skipped or system item.
            foreach(var item in items.Where(i=>i.HasPosition))Subtract(free,Inflate(new Area{X=item.X,Y=item.Y,Width=sx,Height=sy},2));
            var candidates=new List<Item>();
            foreach(var item in items)
            {
                if(protectedIds.Contains(item.Id)){plan.Kept++;continue;}
                if(!item.FileSystem||!item.HasPosition){plan.Unsupported++;continue;}
                candidates.Add(item);
            }
            plan.Eligible=candidates.Count;
            for(int category=0;category<Titles.Length;category++)
            {
                var bucket=candidates.Where(i=>Category(i)==category).OrderBy(i=>i.Name??i.Path??i.Id,StringComparer.OrdinalIgnoreCase)
                    .ThenBy(i=>i.Id,StringComparer.Ordinal).ToList();int offset=0,part=0;
                while(offset<bucket.Count&&existingCount+plan.Groups.Count<32)
                {
                    Area chosen=null;int chosenColumns=0,take=0;long bestSize=Int64.MaxValue;double bestAspect=Double.MaxValue;
                    foreach(var area in free)
                    {
                        int maxColumns=IconColumns(area.Width,sx),maxRows=(area.Height-th-16)/sy;
                        if(maxColumns<1||maxRows<1)continue;
                        int amount=Math.Min(bucket.Count-offset,maxColumns*maxRows);
                        for(int columns=1;columns<=Math.Min(maxColumns,amount);columns++)
                        {
                            int rows=(amount+columns-1)/columns;if(rows>maxRows)continue;
                            int width=columns*sx+HorizontalPadding*2,height=rows*sy+th+16;
                            long size=(long)width*height;double aspect=Math.Abs((double)width/height-1.25);
                            if(amount>take||(amount==take&&(size<bestSize||(size==bestSize&&aspect<bestAspect))))
                            {chosen=new Area{X=area.X,Y=area.Y,Width=width,Height=height};chosenColumns=columns;take=amount;bestSize=size;bestAspect=aspect;}
                        }
                    }
                    if(chosen==null)break;
                    var group=new PlannedGroup{Id=nextId+plan.Groups.Count,Title=Titles[category]+(++part==1?"":" "+part),Bounds=chosen};
                    for(int i=0;i<take;i++)
                    {
                        var item=bucket[offset+i];group.Members.Add(item.Id);
                        plan.Placements.Add(new Placement{Id=item.Id,X=chosen.X+HorizontalPadding+(i%chosenColumns)*sx,Y=chosen.Y+th+10+(i/chosenColumns)*sy});
                    }
                    plan.Groups.Add(group);offset+=take;Subtract(free,Inflate(chosen,8));
                }
            }
            plan.Skipped=plan.Eligible-plan.Placements.Count;return plan;
        }
    }
}
