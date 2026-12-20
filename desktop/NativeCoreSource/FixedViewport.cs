using System;using System.Collections.Generic;using System.IO;using System.Linq;
namespace Yue.DesktopCore
{
    // Pure model: immutable frame geometry, complete visible rows, no Shell calls.
    internal static class FixedViewport
    {
        internal sealed class Bounds {public int X,Y,Width,Height;}
        internal sealed class Cell {public string Id;public int LogicalIndex,Row,Column,X,Y;}
        internal sealed class Layout
        {
            public Bounds Frame;public string[] Order;public Cell[] Visible;
            public int SpacingX,SpacingY,TitleHeight,ScrollbarWidth,Columns,RowsCapacity,TotalRows,RowOffset,MaxRowOffset,FirstVisible,MinimumWidth,MinimumHeight;
            public bool HasViewport,NeedsScrollbar;
        }
        internal sealed class Thumb {public int Top,Height,TrackHeight;}
        internal static int ToLogicalInsertion(Layout viewport,int localSlot)
        {
            if(viewport==null)throw new ArgumentNullException("viewport");
            if(!viewport.HasViewport||localSlot<0||localSlot>viewport.Visible.Length)throw new InvalidDataException("捲動區的插入位置已變更。");
            return viewport.FirstVisible+localSlot;
        }
        internal static int RevealOffset(Layout viewport,int logicalIndex)
        {
            if(viewport==null)throw new ArgumentNullException("viewport");
            if(logicalIndex<0||logicalIndex>=viewport.Order.Length)throw new ArgumentOutOfRangeException("logicalIndex");
            if(!viewport.HasViewport)return 0;int row=logicalIndex/viewport.Columns;
            return Math.Max(0,Math.Min(viewport.MaxRowOffset,row<viewport.RowOffset?row:row>=viewport.RowOffset+viewport.RowsCapacity?row-viewport.RowsCapacity+1:viewport.RowOffset));
        }
        internal static Thumb ScrollThumb(Layout viewport,int trackHeight,int minimumThumb)
        {
            if(viewport==null)throw new ArgumentNullException("viewport");if(trackHeight<0||minimumThumb<0)throw new ArgumentOutOfRangeException();
            int height=trackHeight;
            if(viewport.NeedsScrollbar&&trackHeight>0)height=Math.Min(trackHeight,Math.Max(minimumThumb,(int)(((long)trackHeight*viewport.RowsCapacity+viewport.TotalRows/2)/viewport.TotalRows)));
            int travel=trackHeight-height,top=viewport.MaxRowOffset>0?(int)(((long)travel*viewport.RowOffset+viewport.MaxRowOffset/2)/viewport.MaxRowOffset):0;
            return new Thumb{Top=top,Height=height,TrackHeight=trackHeight};
        }
        internal static int OffsetFromThumb(Layout viewport,Thumb thumb,int top)
        {
            if(viewport==null||thumb==null)throw new ArgumentNullException();int travel=thumb.TrackHeight-thumb.Height;if(travel<=0||viewport.MaxRowOffset<=0)return 0;
            int clamped=Math.Max(0,Math.Min(top,travel));return (int)(((long)clamped*viewport.MaxRowOffset+travel/2)/travel);
        }
        internal static Layout Build(Bounds frame,IEnumerable<string> order,int rowOffset,int spacingX,int spacingY,int titleHeight,int scrollbarWidth)
        {
            if(frame==null||order==null)throw new ArgumentNullException();
            if(frame.Width<1||frame.Height<1||frame.Width>32768||frame.Height>32768||Math.Abs((long)frame.X)>1000000||Math.Abs((long)frame.Y)>1000000||
                spacingX<=0||spacingY<=0||spacingX>4096||spacingY>4096||titleHeight<0||titleHeight>1024||scrollbarWidth<0||scrollbarWidth>1024)
                throw new InvalidDataException("固定分類框尺寸或圖示間距不正確。");
            string[] ids=order.ToArray();
            if(ids.Length>2048||ids.Any(String.IsNullOrEmpty)||ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length)
                throw new InvalidDataException("固定分類框的邏輯成員資料不正確。");
            int sx=Math.Max(60,spacingX),sy=Math.Max(65,spacingY);
            // The scrollbar is contained by the 25px right gutter; it does
            // not add a second reservation to the content width.
            scrollbarWidth=Math.Min(25,scrollbarWidth);
            int columns=Math.Max(0,(frame.Width-50)/sx),rows=Math.Max(0,(frame.Height-titleHeight-16)/sy);
            int totalRows=columns>0?(ids.Length+columns-1)/columns:0;bool viewport=columns>0&&rows>0;
            int maxOffset=viewport?Math.Max(0,totalRows-rows):0,offset=Math.Max(0,Math.Min(rowOffset,viewport?Math.Max(0,totalRows-rows):0));
            int first=viewport?offset*columns:0,visibleCount=viewport?Math.Max(0,Math.Min(ids.Length-first,rows*columns)):0;
            var cells=new Cell[visibleCount];
            for(int i=0;i<visibleCount;i++){int logical=first+i;cells[i]=new Cell{Id=ids[logical],LogicalIndex=logical,Row=logical/columns,Column=logical%columns,
                X=frame.X+25+(logical%columns)*sx,Y=frame.Y+titleHeight+10+(logical/columns-offset)*sy};}
            return new Layout{Frame=new Bounds{X=frame.X,Y=frame.Y,Width=frame.Width,Height=frame.Height},Order=ids,Visible=cells,
                SpacingX=sx,SpacingY=sy,TitleHeight=titleHeight,ScrollbarWidth=scrollbarWidth,Columns=columns,RowsCapacity=rows,TotalRows=totalRows,
                RowOffset=offset,MaxRowOffset=maxOffset,FirstVisible=first,HasViewport=viewport,NeedsScrollbar=viewport&&totalRows>rows,
                MinimumWidth=50+sx,MinimumHeight=titleHeight+16+sy};
        }
    }
}
