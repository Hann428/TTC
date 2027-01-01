using System.Buffers.Binary;

namespace CheatL.Core.SaveFiles;

// Quiescent, complete WAL generations only. Never open the player's database with SQLite.
// SHM is evidence for the commit boundary, not a trusted page locator.
internal sealed record SqliteJournal(SaveFileSnapshot Wal,SaveFileSnapshot Shm)
{
    internal const string LogCopy=".pages";
    internal const string IndexCopy=".index";
    internal static InvalidDataException Bad()=>new("存档仍在使用或记录不完整。请关闭游戏后重新打开存档。");
    internal static SqliteJournal Capture(string path)
    {
        if (File.Exists(path+"-journal") || !File.Exists(path+"-wal") || !File.Exists(path+"-shm")) throw Bad();
        var copy=new SqliteJournal(SaveFormatDetector.ReadSnapshot(path+"-wal"),SaveFormatDetector.ReadSnapshot(path+"-shm"));
        copy.Verify(path);
        return copy;
    }
    internal void Verify(string path)
    {
        if (File.Exists(path+"-journal") || !File.Exists(path+"-wal") || !File.Exists(path+"-shm")
            || !Wal.Matches(SaveFormatDetector.ReadSnapshot(path+"-wal"))
            || !Shm.Matches(SaveFormatDetector.ReadSnapshot(path+"-shm"))) throw Bad();
    }

    static uint Big(byte[] b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));
    static uint Little(byte[] b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    static (uint X,uint Y) Sum(byte[] b,int off,int len,bool big,(uint X,uint Y) value=default)
    {
        uint Word(int p)=>big?Big(b,p):Little(b,p);
        for (int end=off+len;off<end;off+=8)
        {
            value.X=unchecked(value.X+Word(off)+value.Y);
            value.Y=unchecked(value.Y+Word(off+4)+value.X);
        }
        return value;
    }

    internal byte[] Committed(byte[] main)
    {
        var w=Wal.Bytes;var s=Shm.Bytes;
        if (main.Length<512 || !SqliteSaveReader.HasMagic(main) || main[18]!=2 || main[19]!=2 ||
            w.Length<32 || s.Length<32768 || s.Length%32768!=0 ||
            Big(w,0) is not (0x377f0682 or 0x377f0683) || Big(w,4)!=3007000 ||
            !s.AsSpan(0,48).SequenceEqual(s.AsSpan(48,48)) || Little(s,0)!=3007000 || s[12]!=1 ||
            !w.AsSpan(16,8).SequenceEqual(s.AsSpan(32,8)) || Sum(s,0,40,false)!=(Little(s,40),Little(s,44))) throw Bad();
        int size=(int)Big(w,8);
        if (size is <512 or >65536 || (size&(size-1))!=0 || main.Length%size!=0 ||
            BinaryPrimitives.ReadUInt16BigEndian(main.AsSpan(16))!=(size==65536?1:size) ||
            BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(14))!=(size==65536?1:size)) throw Bad();
        bool big=w[3]==0x83;
        var sum=Sum(w,0,24,big);
        int frame=24+size;
        uint pages=Little(s,20), count=Little(s,16);
        if (count==0 || count* (long)frame!=w.Length-32 || pages==0 || (long)pages*size>SaveFormatDetector.MaximumBytes ||
            sum!=(Big(w,24),Big(w,28)) || Little(s,96)>count || s[13]!=(big?1:0)) throw Bad();
        var image=new byte[(int)pages*size];
        main.AsSpan(0,Math.Min(main.Length,image.Length)).CopyTo(image);
        uint committed=0;
        for(int p=32;p<w.Length;p+=frame)
        {
            uint page=Big(w,p);
            if (page==0 || page>SaveFormatDetector.MaximumBytes/size || !w.AsSpan(p+8,8).SequenceEqual(w.AsSpan(16,8))) throw Bad();
            sum=Sum(w,p+24,size,big,Sum(w,p,8,big,sum));
            if (sum!=(Big(w,p+16),Big(w,p+20))) throw Bad();
            committed=Big(w,p+4);
            if (page<=pages) w.AsSpan(p+24,size).CopyTo(image.AsSpan(((int)page-1)*size));
        }
        if (committed!=pages || sum!=(Little(s,24),Little(s,28)) || !SqliteSaveReader.HasMagic(image) ||
            Big(image,28)!=pages || image[18]!=2 || image[19]!=2) throw Bad();
        return image;
    }
}
