using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

// Preserve the approved Z and black inner disc, with no rim
// and no outer tile. Blue/violet diagonal bloom has a soft, elongated silhouette.
internal static class RenderHaloIcon
{
    static readonly int[] Sizes = {16,20,24,32,48,64,128,256};
    const float Radius = 216f;
    const float Center = 320f;
    const float Canvas = 640f;
    static readonly Color Lime = Color.FromArgb(229,255,49);
    static readonly PointF[] Letter = {
        new PointF(-100,100),new PointF(475,-30),new PointF(20,430),
        new PointF(575,285),new PointF(450,430),new PointF(700,370)};

    static double Lobe(double angle,double center,double width)
    {
        double delta=Math.Atan2(Math.Sin(angle-center),Math.Cos(angle-center));
        return Math.Exp(-delta*delta/(2*width*width));
    }

    static Bitmap Render(int size)
    {
        int work=size<256?size*4:size;
        var image=new Bitmap(work,work,PixelFormat.Format32bppArgb);
        double scale=work/(double)Canvas;
        var pixels=new byte[work*work*4];
        for(int y=0;y<work;y++)for(int x=0;x<work;x++)
        {
            double dx=(x+.5)/scale-Center,dy=(y+.5)/scale-Center;
            double radius=Math.Sqrt(dx*dx+dy*dy),distance=radius-Radius;
            int index=(y*work+x)*4;
            if(distance<0)continue;
            double angle=Math.Atan2(dy,dx);
            double blue=Lobe(angle,-Math.PI/4,.55),purple=Lobe(angle,3*Math.PI/4,.59);
            double axis=angle+Math.PI/4;
            double outerRadius=1/Math.Sqrt(Math.Cos(axis)*Math.Cos(axis)/(340*340)
                +Math.Sin(axis)*Math.Sin(axis)/(254*254));
            if(radius>=outerRadius)continue;
            double strength=.22+.72*blue+.75*purple;
            double width=11+47*blue+50*purple;
            double falloff=Math.Exp(-distance*distance/(2*width*width));
            double fade=Math.Max(0,Math.Min(1,(outerRadius-radius)/26));
            fade=fade*fade*(3-2*fade);
            double alpha=Math.Min(.85,strength*falloff)*fade;
            double mix=purple/(blue+purple+.000001);
            pixels[index]=255;
            pixels[index+1]=(byte)Math.Round(149-83*mix);
            pixels[index+2]=(byte)Math.Round(45+115*mix);
            pixels[index+3]=(byte)Math.Round(255*alpha);
        }
        var data=image.LockBits(new Rectangle(0,0,work,work),ImageLockMode.WriteOnly,PixelFormat.Format32bppArgb);
        try{System.Runtime.InteropServices.Marshal.Copy(pixels,0,data.Scan0,pixels.Length);}
        finally{image.UnlockBits(data);}
        using(var g=Graphics.FromImage(image))using(var disc=new GraphicsPath())
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.ScaleTransform((float)scale,(float)scale);
            disc.AddEllipse(Center-Radius,Center-Radius,Radius*2,Radius*2);
            using(var fill=new SolidBrush(Color.FromArgb(17,17,17)))g.FillPath(fill,disc);
            g.SetClip(disc);
            var state=g.Save();
            g.TranslateTransform(Center,Center);
            g.ScaleTransform(Radius/248f,Radius/248f);
            g.TranslateTransform(-256,-256);
            using(var pen=new Pen(Lime,110))
            {
                pen.LineJoin=LineJoin.Bevel;pen.StartCap=pen.EndCap=LineCap.Flat;
                g.DrawLines(pen,Letter);
            }
            g.Restore(state);g.ResetClip();
        }
        if(work==size)return image;
        var reduced=new Bitmap(size,size,PixelFormat.Format32bppArgb);
        using(var g=Graphics.FromImage(reduced))
        {
            g.Clear(Color.Transparent);
            g.CompositingMode=CompositingMode.SourceCopy;
            g.CompositingQuality=CompositingQuality.HighQuality;
            g.InterpolationMode=InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode=PixelOffsetMode.HighQuality;
            using(var attributes=new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(image,new Rectangle(0,0,size,size),0,0,work,work,GraphicsUnit.Pixel,attributes);
            }
        }
        image.Dispose();return reduced;
    }

    static int Main(string[] args)
    {
        if(args.Length!=1)return 2;
        string folder=Path.GetFullPath(args[0]);Directory.CreateDirectory(folder);
        using(var master=Render(1024))master.Save(Path.Combine(folder,"maono-pro-z-diagonal-transparent.png"),ImageFormat.Png);
        var frames=new List<byte[]>();
        foreach(int size in Sizes)using(var b=Render(size))using(var stream=new MemoryStream())
        {
            b.Save(stream,ImageFormat.Png);frames.Add(stream.ToArray());
            b.Save(Path.Combine(folder,"frame-"+size+".png"),ImageFormat.Png);
        }
        using(var writer=new BinaryWriter(File.Create(Path.Combine(folder,"maono-pro-z-diagonal-transparent.ico"))))
        {
            writer.Write((ushort)0);writer.Write((ushort)1);writer.Write((ushort)Sizes.Length);
            int offset=6+16*Sizes.Length;
            for(int i=0;i<Sizes.Length;i++)
            {
                writer.Write((byte)(Sizes[i]==256?0:Sizes[i]));writer.Write((byte)(Sizes[i]==256?0:Sizes[i]));
                writer.Write((byte)0);writer.Write((byte)0);writer.Write((ushort)1);writer.Write((ushort)32);
                writer.Write(frames[i].Length);writer.Write(offset);offset+=frames[i].Length;
            }
            foreach(var frame in frames)writer.Write(frame);
        }
        using(var sheet=new Bitmap(800,440))using(var g=Graphics.FromImage(sheet))
        using(var white=new SolidBrush(Color.White))using(var font=new Font("Segoe UI",11))
        {
            g.Clear(Color.FromArgb(24,24,24));
            using(var light=new SolidBrush(Color.FromArgb(218,218,218)))
            using(var grey=new SolidBrush(Color.FromArgb(181,181,181)))
            {
                for(int y=0;y<440;y+=16)for(int x=400;x<800;x+=16)
                    g.FillRectangle(((x/16+y/16)%2==0)?light:grey,x,y,16,16);
            }
            using(var black=new SolidBrush(Color.FromArgb(30,30,30)))
                g.DrawString("Transparent / checker",font,black,420,15);
            g.DrawString("Dark background",font,white,20,15);
            foreach(int x in new[]{72,472})
            {
                using(var large=Render(256))g.DrawImageUnscaled(large,x,54);
                using(var small=Render(48))g.DrawImageUnscaled(small,x+104,348);
            }
            g.DrawString("256 px",font,white,20,316);
            g.DrawString("48 px",font,white,20,365);
            using(var black=new SolidBrush(Color.FromArgb(30,30,30)))
            {
                g.DrawString("256 px",font,black,420,316);
                g.DrawString("48 px",font,black,420,365);
            }
            sheet.Save(Path.Combine(folder,"preview.png"),ImageFormat.Png);
        }
        Console.WriteLine("TMP-only transparent diagonal halo: master, eight ICO frames, 48/256 dark/checker preview; Z and black inner disc preserved.");
        return 0;
    }
}
