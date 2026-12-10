using System;
using System.Collections.Generic;


internal sealed class PageMatch
{
    internal long Start;
    internal int Hero, Duration;
    internal string Mode, Outcome;

    internal static string ModeName(int game, int match)
    {
        if (game == 4) return "Street Brawl";
        switch (match)
        {
            case 1: return "일반";
            case 2: return "사용자 설정";
            case 3: return "협동 봇";
            case 4: return "랭크";
            default: return "모드 미확인";
        }
    }

    internal static string ResultName(int winner, int team)
    {
        return winner < 0 || winner > 1 || team < 0 || team > 1 ? "승패 미확인" : winner == team ? "승리" : "패배";
    }
}


internal sealed class PageHistory
{
    private readonly HashSet<ulong> ownRequests = new HashSet<ulong>();
    private readonly Dictionary<ulong, Dictionary<long, PageMatch>> replies = new Dictionary<ulong, Dictionary<long, PageMatch>>();
    internal readonly Dictionary<long, PageMatch> Found = new Dictionary<long, PageMatch>();
    internal IDictionary<long, PageMatch> Known = new Dictionary<long, PageMatch>();
    internal uint Owner { get { return owner; } }
    private uint owner;
    private int process;
    internal long OwnPageRequests { get; private set; }

    internal void Begin(uint account, int pid)
    {
        if (owner != account || process != pid)
        {
            ownRequests.Clear(); replies.Clear(); Found.Clear();
            OwnPageRequests = 0;
            owner = account; process = pid;
        }
    }

    internal Dictionary<long,PageMatch> PendingRows = new Dictionary<long,PageMatch>();

    // An owned page may outlive its transport frame. Recover only the duration
    // of a previously identified row with the same ID, start time and hero.
    internal void ReadDurations(byte[] bytes, int size)
    {
        foreach (var row in PendingRows)
        {
            if (Found.ContainsKey(row.Key) && Found[row.Key].Duration>0) continue;
            for (int pos=0; pos+104<=size;)
            {
                int at=Array.IndexOf(bytes,(byte)row.Key,pos,size-103-pos);
                if (at<0) break;
                pos=at+1;
                if ((at&7)!=0 || BitConverter.ToInt64(bytes,at)!=row.Key ||
                    BitConverter.ToUInt32(bytes,at+16)!=row.Value.Start ||
                    BitConverter.ToInt32(bytes,at+8)!=row.Value.Hero ||
                    BitConverter.ToUInt32(bytes,at+20)>1 || BitConverter.ToUInt32(bytes,at+24)>1 ||
                    BitConverter.ToUInt32(bytes,at+100)>3) continue;
                int duration=BitConverter.ToInt32(bytes,at+12);
                if (duration<=0 || duration>10800) continue;
                Found[row.Key]=new PageMatch { Start=row.Value.Start, Hero=row.Value.Hero, Duration=duration,
                    Mode=row.Value.Mode, Outcome=row.Value.Outcome };
                break;
            }
        }
    }

    // Read only the two framed Game Coordinator messages for match history.
    // The response carries no profile ID. Match its job to a request for the active account.
    internal void Extract(byte[] b, int size)
    {
        // A payload can outlive its transport header. Attribute that page only when
        // multiple distinct matches agree with this player's verified time and hero.
        if (Known.Count >= 2) ExtractAnchoredPages(b, size);
        if (PendingRows.Count>0) ReadDurations(b,size);
        for (int i = 0; i + 8 < size;)
        {
            int marker = Array.IndexOf(b, (byte)0x80, i + 3, size - i - 3);
            if (marker < 0 || marker + 5 >= size) break;
            i = marker - 2;
            bool request = b[marker-3] == 0x98;
            if ((!request && b[marker-3] != 0x99) || b[marker-2] != 0x23 || b[marker-1] != 0) continue;
            int length = BitConverter.ToInt32(b, marker+1);
            int pos = marker+5;
            if (length < 9 || length > 512 || pos+length+2 > size) continue;
            int end = pos+length;
            ulong job=0;
            while(pos<end)
            {
                ulong tag, value;
                if(!Var(b,ref pos,end,out tag) || !Value(b,ref pos,end,tag,out value)) break;
                if(tag==(request ? 81UL : 89UL)) job=value;
            }
            if(pos!=end || job==0 || job==ulong.MaxValue) continue;
            if(request)
            {
                ulong account;
                if(b[pos++]!=8 || !Var(b,ref pos,size,out account) || account!=owner || owner==0) continue;
                if(ownRequests.Count>=2048 && !ownRequests.Contains(job)) ownRequests.Clear();
                if (ownRequests.Add(job)) OwnPageRequests++;
            }
            else
            {
                var rows=Rows(b,pos,size);
                if(rows.Count==0) continue;
                if(replies.Count>=256 && !replies.ContainsKey(job)) replies.Clear();
                replies[job]=rows;
            }
            Dictionary<long,PageMatch> page;
            if(ownRequests.Contains(job) && replies.TryGetValue(job,out page))
            {
                foreach(var row in page) Found[row.Key]=row.Value;
                replies.Remove(job);
            }
        }
    }

    private void ExtractAnchoredPages(byte[] b, int size)
    {
        int offset=0;
        while (offset<size-12)
        {
            int index=Array.IndexOf(b,(byte)8,offset,size-offset-12);
            if(index<0) break;
            offset=index+1;
            if(b[index+1]!=1 || (b[index+2]!=16 && b[index+2]!=26)) continue;
            int pos=index+2;
            ulong n;
            if(b[pos]==16) { pos++; if(!Var(b,ref pos,size,out n)) continue; }
            if(pos>=size || b[pos++]!=26 || !Var(b,ref pos,size,out n) || n<12 || n>1024 || n>(ulong)(size-pos) || b[pos]!=8) continue;
            var rows=Rows(b,index,size);
            int anchors=0;
            foreach(var row in rows)
            {
                PageMatch known;
                if(!Known.TryGetValue(row.Key,out known) || known.Hero <= 0) continue;
                if(known.Hero!=row.Value.Hero || known.Start!=row.Value.Start) { anchors=0; break; }
                anchors++;
            }
            if(anchors>=2)
                foreach(var row in rows) Found[row.Key]=row.Value;
        }
    }

    private static Dictionary<long,PageMatch> Rows(byte[] b,int pos,int end)
    {
        var rows=new Dictionary<long,PageMatch>();
        if(b[pos++]!=8 || b[pos++]!=1) return rows;
        ulong n;
        if(pos<end && b[pos]==16) { pos++; if(!Var(b,ref pos,end,out n)) return rows; }
        while(pos<end && b[pos++]==26 && rows.Count<128)
        {
            if(!Var(b,ref pos,end,out n) || n<8 || n>1024 || n>(ulong)(end-pos)) break;
            int limit=pos+(int)n;
            long id=0, start=0;
            int hero=0, duration=0, mode=-1, game=-1, team=-1, result=-1;
            while(pos<limit)
            {
                ulong tag,value;
                if(!Var(b,ref pos,limit,out tag) || !Value(b,ref pos,limit,tag,out value)) return rows;
                switch(tag)
                {
                    case 8: id=(long)value; break;
                    case 16: hero=(int)value; break;
                    case 24: duration=value<=10800 ? (int)value : 0; break;
                    case 32: start=(long)value; break;
                    case 40: result=(int)value; break;
                    case 48: team=(int)value; break;
                    case 152: mode=(int)value; break;
                    case 160: game=(int)value; break;
                }
            }
            if(id<=0 || hero<=0 || start<1577836800 || start>uint.MaxValue) break;
            rows[id]=new PageMatch { Start=start, Hero=hero, Duration=duration, Mode=PageMatch.ModeName(game,mode), Outcome=PageMatch.ResultName(result,team) };
        }
        return rows;
    }
    private static bool Var(byte[] b,ref int pos,int end,out ulong value)
    {
        value=0;
        for(int shift=0;shift<64 && pos<end;shift+=7)
        {
            byte c=b[pos++];
            if(shift==63 && c>1) return false;
            value|=(ulong)(c&127)<<shift;
            if(c<128) return true;
        }
        return false;
    }
    private static bool Value(byte[] b,ref int pos,int end,ulong tag,out ulong value)
    {
        value=0;
        if(tag<8) return false;
        switch(tag&7)
        {
            case 0: return Var(b,ref pos,end,out value);
            case 1: if(end-pos<8) return false; value=BitConverter.ToUInt64(b,pos); pos+=8; return true;
            case 2: ulong length; if(!Var(b,ref pos,end,out length) || length>(ulong)(end-pos)) return false; pos+=(int)length; return true;
            case 5: if(end-pos<4) return false; pos+=4; return true;
            default: return false;
        }
    }
}
