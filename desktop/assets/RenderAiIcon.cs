using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Overlay only: the approved Z, black disc and diagonal halo remain in the
// supplied base artwork. AI uses the same #FF72C6 as the voice buttons.
internal static class RenderAiIcon
{
    static readonly Color Pink = Color.FromArgb(255,114,198);
    static readonly int[] Sizes = {16,20,24,32,48,64,128,256};

    static Bitmap Overlay(Bitmap original)
    {
        var output=new Bitmap(original.Width,original.Height,PixelFormat.Format32bppArgb);
        using(var g=Graphics.FromImage(output))
        using(var glyphs=new GraphicsPath())
        using(var family=new FontFamily("Segoe UI"))
        using(var format=(StringFormat)StringFormat.GenericTypographic.Clone())
        using(var brush=new SolidBrush(Pink))
        {
            g.CompositingMode=CompositingMode.SourceCopy;
            g.DrawImageUnscaled(original,0,0);
            g.CompositingMode=CompositingMode.SourceOver;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            glyphs.AddString("AI",family,(int)FontStyle.Bold,128,new PointF(0,0),format);
            RectangleF bounds=glyphs.GetBounds();
            // Like the original Link icon, a small word sits at bottom right.
            // The tiny Windows sizes use a slightly larger mark for legibility.
            float width=Math.Max(original.Width*.245f,5.6f);
            float ratio=width/bounds.Width;
            float x=original.Width-Math.Max(original.Width*.055f,1.6f)-width;
            float y=original.Height-Math.Max(original.Height*.07f,1.6f)-bounds.Height*ratio;
            using(var transform=new Matrix())
            {
                transform.Translate(x,y);
                transform.Scale(ratio,ratio);
                transform.Translate(-bounds.X,-bounds.Y);
                glyphs.Transform(transform);
            }
            g.FillPath(brush,glyphs);
        }
        return output;
    }

    static int Main(string[] args)
    {
        if(args.Length!=3)return 2;
        byte[] ico=File.ReadAllBytes(args[0]);
        string folder=Path.GetFullPath(args[2]);Directory.CreateDirectory(folder);
        int count=BitConverter.ToUInt16(ico,4);
        var frames=new Dictionary<int,byte[]>();
        for(int n=0;n<count;n++)
        {
            int entry=6+n*16;
            int size=ico[entry]==0?256:ico[entry];
            int length=BitConverter.ToInt32(ico,entry+8),offset=BitConverter.ToInt32(ico,entry+12);
            using(var stream=new MemoryStream(ico,offset,length))
            using(var original=new Bitmap(stream))
            using(var image=Overlay(original))
            using(var encoded=new MemoryStream())
            {
                image.Save(encoded,ImageFormat.Png);frames.Add(size,encoded.ToArray());
                image.Save(Path.Combine(folder,"frame-"+size+".png"),ImageFormat.Png);
            }
        }
        using(var original=new Bitmap(args[1]))using(var master=Overlay(original))
            master.Save(Path.Combine(folder,"maono-pro-z-ai-v521.png"),ImageFormat.Png);
        using(var writer=new BinaryWriter(File.Create(Path.Combine(folder,"maono-pro-z-ai-v521.ico"))))
        {
            writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)Sizes.Length);
            int offset=6+16*Sizes.Length;
            foreach(int size in Sizes)
            {
                writer.Write((byte)(size==256?0:size));writer.Write((byte)(size==256?0:size));
                writer.Write((byte)0);writer.Write((byte)0);writer.Write((ushort)1);writer.Write((ushort)32);
                writer.Write(frames[size].Length);writer.Write(offset);offset+=frames[size].Length;
            }
            foreach(int size in Sizes)writer.Write(frames[size]);
        }
        using(var sheet=new Bitmap(800,380))using(var g=Graphics.FromImage(sheet))
        using(var font=new Font("Segoe UI",10))using(var light=new SolidBrush(Color.Gainsboro))
        {
            g.Clear(Color.FromArgb(24,24,24));
            g.DrawString("Maono Pro · AI #FF72C6",font,light,24,18);
            using(var master=new Bitmap(Path.Combine(folder,"maono-pro-z-ai-v521.png")))
                g.DrawImage(master,new Rectangle(30,65,256,256));
            int x=340;
            foreach(int size in new[]{64,48,32,24,16})
            {
                using(var image=new Bitmap(Path.Combine(folder,"frame-"+size+".png")))
                    g.DrawImageUnscaled(image,x,165);
                g.DrawString(size+" px",font,light,x,245);
                x+=82;
            }
            sheet.Save(Path.Combine(folder,"preview.png"),ImageFormat.Png);
        }
        Console.WriteLine("Pink AI overlay, original base artwork preserved, 8 native ICO frames.");
        return 0;
    }
}
