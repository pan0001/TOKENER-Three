using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace TOKENER
{
    internal sealed class TokenSeries
    {
        internal const int Length=62;
        internal readonly long?[] Days=new long?[Length];
        internal readonly long[] Input=new long[Length], Output=new long[Length], Cache=new long[Length];
        internal readonly DateTime Start,End;
        internal int Files,Issues,Records;
        internal Dictionary<string,ClaudeTokenUsage.LogIndex> ClaudeFiles;
        internal Dictionary<string,GeminiUsage.Database> GoogleFiles;
        internal TokenSeries(DateTime today)
        {
            End=today.Date;
            Start=End.AddDays(1-Length);
        }
        internal bool Includes(DateTime when)=>when>=Start && when.Date<=End;
        internal void Add(DateTime when,long input,long output,long cached)
        {
            int i=Length-1-(End-when.Date).Days;
            if(i<0 || i>=Length || input<0 || output<0 || cached<0) return;
            checked
            {
                long total=input+output+cached;
                Days[i]=Days[i].GetValueOrDefault()+total;
                Input[i]+=input; Output[i]+=output; Cache[i]+=cached;
                Records++;
            }
        }
        internal static bool Safe(FileSystemInfo item) =>
            item.Exists && (item.Attributes & FileAttributes.ReparsePoint)==0;
        internal static IEnumerable<FileInfo> Under(DirectoryInfo root,string pattern)
        {
            if(!Safe(root)) return Enumerable.Empty<FileInfo>();
            return root.EnumerateFiles(pattern).Where(Safe);
        }
    }

    // Windows ships winsqlite3. Only read the generation metadata and step timestamps.
    // Do not copy or open the full-text index, step_payload, or chat transcripts.
    internal static class GeminiUsage
    {
        const string Library="winsqlite3.dll";
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int count,out IntPtr stmt,IntPtr tail);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern int sqlite3_column_bytes(IntPtr stmt,int col);
        [DllImport(Library,CallingConvention=CallingConvention.Cdecl)]
        static extern IntPtr sqlite3_column_blob(IntPtr stmt,int col);
        static byte[] Utf(string value)=>Encoding.UTF8.GetBytes(value+"\0");
        // SQLite owns each blob until sqlite3_step advances the statement.
        // Consume its bounded view here and copy only the small IDs we retain.
        static IEnumerable<Wire> Rows(IntPtr db,string sql)
        {
            IntPtr stmt;
            if(sqlite3_prepare_v2(db,Utf(sql),-1,out stmt,IntPtr.Zero)!=0) throw new InvalidDataException();
            try
            {
                int rc;
                while((rc=sqlite3_step(stmt))==100)
                {
                    IntPtr address=sqlite3_column_blob(stmt,0);
                    int size=sqlite3_column_bytes(stmt,0);
                    if(address==IntPtr.Zero || size==0) continue;
                    if(size<0 || size>4*1024*1024) throw new InvalidDataException();
                    yield return new Wire(address,0,size);
                }
                if(rc!=101) throw new IOException("SQLite read failed.");
            }
            finally { sqlite3_finalize(stmt); }
        }

        // Walk the specific protobuf fields needed for accounting. Skip all unknown
        // fields, with length checks for partial writes or a different schema.
        struct Wire
        {
            readonly IntPtr buffer;
            readonly int start,stop;
            internal Wire(IntPtr bytes,int p,int len){buffer=bytes;start=p;stop=p+len;}
            ulong Var(ref int i)
            {
                ulong n=0;
                for(int shift=0;shift<=63 && i<stop;shift+=7)
                {
                    byte b=Marshal.ReadByte(buffer,i++);
                    if(shift==63 && b>1) break;
                    n|=(ulong)(b&127)<<shift;
                    if(b<128)return n;
                }
                throw new InvalidDataException();
            }
            bool Find(int field,int wire,out Wire slice,out long number)
            {
                int i=start;
                slice=default(Wire);number=0;
                while(i<stop)
                {
                    ulong tag=Var(ref i);
                    int kind=(int)(tag&7);
                    bool match=kind==wire && tag>>3==(ulong)field;
                    if(kind==0)
                    {
                        ulong v=Var(ref i);
                        if(match){number=checked((long)v);return true;}
                        continue;
                    }
                    int n;
                    if(kind==2)n=checked((int)Var(ref i));
                    else if(kind==1 || kind==5)n=kind==1?8:4;
                    else throw new InvalidDataException();
                    if(n>stop-i)throw new InvalidDataException();
                    if(match){slice=new Wire(buffer,i,n);return true;}
                    i+=n;
                }
                return false;
            }
            internal long Number(int n){Find(n,0,out _,out long v);return v;}
            internal Wire Part(int n){Find(n,2,out Wire part,out _);return part;}
            byte[] Copy()
            {
                int length=stop-start;
                if(length<=0 || length>160)return Array.Empty<byte>();
                var value=new byte[length];
                Marshal.Copy(IntPtr.Add(buffer,start),value,0,length);
                return value;
            }
            internal string Name => Encoding.UTF8.GetString(Copy());
            internal string Id => Convert.ToBase64String(Copy());
        }
        internal sealed class Generation
        {
            internal string Id;
            internal DateTime Date;
            internal long Input,Output,Cache;
        }
        internal sealed class Database
        {
            internal string Stamp;
            internal readonly List<Generation> Rows=new List<Generation>();
        }

        // A SQLite writer can keep a fixed-size WAL open for a long time.
        // Include the change counter, WAL generation and shared WAL-index header
        // so a commit can invalidate the entry even before mtime is updated.
        static string Stamp(string path)
        {
            string Part(string suffix,int header)
            {
                var f=new FileInfo(path+suffix);
                if(!f.Exists)return "-";
                if(!TokenSeries.Safe(f))throw new IOException();
                var buf=new byte[header];
                using(var stream=new FileStream(f.FullName,FileMode.Open,FileAccess.Read,
                    FileShare.ReadWrite|FileShare.Delete,1))
                {
                    int n=stream.Read(buf,0,header);
                    // Even a reader updates SHM lock metadata. Only the WAL
                    // index header changes with commits, not with reader locks.
                    long written=suffix=="-shm"?0:f.LastWriteTimeUtc.Ticks;
                    return f.CreationTimeUtc.Ticks+":"+written+":"+stream.Length+":"+
                        Convert.ToBase64String(buf,0,n);
                }
            }
            return Part("",32)+"|"+Part("-wal",32)+"|"+Part("-shm",48)+"|"+Part("-journal",8);
        }

        // The desktop app writes unrelated session state, even while idle.
        // Read only the newest generation's accounting fields. A WAL commit
        // can change its counters in place without appending a new row.
        static string LatestGeneration(string path)
        {
            IntPtr db=IntPtr.Zero;
            try
            {
                if(sqlite3_open_v2(Utf(path),out db,1,IntPtr.Zero)!=0)throw new IOException();
                foreach(var row in Rows(db,"SELECT data FROM gen_metadata ORDER BY rowid DESC LIMIT 1"))
                {
                    Wire stats=row.Part(1).Part(4);
                    string id=stats.Part(7).Id;
                    // Older records may not have a generation ID. Use the
                    // row index instead: the reader itself can create WAL
                    // sidecars and change file timestamps during inspection.
                    if(id.Length==0)
                        id="row:"+Rows(db,"SELECT CAST(MAX(rowid) AS TEXT) FROM gen_metadata")
                            .Select(value=>value.Name).First();
                    return id+":"+stats.Number(2)+":"+stats.Number(3)+":"+stats.Number(4)+":"+stats.Number(5);
                }
                return "-";
            }
            finally { if(db!=IntPtr.Zero)sqlite3_close(db); }
        }

        // Hash the local hint in memory. No transcript queries or disk index.
        internal static string ActivityStamp(string home=null)
        {
            string root=home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gemini");
            var parts=new List<string>();
            foreach(string kind in new[]{"antigravity","antigravity-cli"})
            {
                var dir=new DirectoryInfo(Path.Combine(root,kind,"conversations"));
                FileAttributes attributes;
                try { attributes=File.GetAttributes(dir.FullName); }
                catch(DirectoryNotFoundException) { continue; }
                catch(FileNotFoundException) { continue; }
                if((attributes & FileAttributes.ReparsePoint)!=0 || !TokenSeries.Safe(dir))return null;
                // A readable, empty conversations directory is a valid hint.
                parts.Add(kind);
                foreach(var file in dir.EnumerateFiles("*.db"))
                {
                    if(!Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name),out var id))continue;
                    if(!TokenSeries.Safe(file))return null;
                    parts.Add(kind+":"+id+":"+LatestGeneration(file.FullName));
                }
            }
            if(parts.Count==0)return null;
            parts.Sort(StringComparer.Ordinal);
            using(var hash=System.Security.Cryptography.SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\n",parts))));
        }

        internal static TokenSeries Read(DateTime today,string home=null,TokenSeries previous=null)
        {
            var result=new TokenSeries(today);
            var index=result.GoogleFiles=new Dictionary<string,Database>(StringComparer.OrdinalIgnoreCase);
            // A different local day can bring previously excluded rows into range.
            var old=previous?.End==result.End ? previous.GoogleFiles : null;
            bool unchanged=old!=null && previous.Issues==0;
            string root=home ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gemini");
            foreach(string kind in new[]{"antigravity","antigravity-cli"})
            try
            {
                var dir=new DirectoryInfo(Path.Combine(root,kind,"conversations"));
                foreach(var file in TokenSeries.Under(dir,"*.db"))
                {
                    if(!Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name),out _)) continue;
                    IntPtr db=IntPtr.Zero;
                    try
                    {
                        string key=file.FullName,stamp=Stamp(key);
                        if(old!=null && old.TryGetValue(key,out var cached) && cached.Stamp==stamp)
                        {
                            index[key]=cached;
                            continue;
                        }
                        unchanged=false;
                        var entry=new Database();
                        int issues=result.Issues;
                        // SQLITE_OPEN_READONLY. An unavailable database never becomes a zero day.
                        if(sqlite3_open_v2(Utf(file.FullName),out db,1,IntPtr.Zero)!=0) throw new IOException();
                        Rows(db,"BEGIN").Count();
                        var stamps=new Dictionary<string,DateTime>();
                        foreach(var step in Rows(db,"SELECT metadata FROM steps WHERE metadata IS NOT NULL"))
                        {
                            string id=step.Part(9).Part(7).Id;
                            if(id.Length==0)continue;
                            long time=step.Part(1).Number(1);
                            if(time>0 && time<=253402300799L && !stamps.ContainsKey(id))
                                stamps.Add(id,DateTimeOffset.FromUnixTimeSeconds(time).LocalDateTime);
                        }
                        foreach(var row in Rows(db,"SELECT data FROM gen_metadata WHERE data IS NOT NULL"))
                        {
                            Wire gen=row.Part(1);
                            if(!gen.Part(19).Name.StartsWith("gemini-",StringComparison.OrdinalIgnoreCase))continue;
                            Wire stats=gen.Part(4);
                            string id=stats.Part(7).Id;
                            if(id.Length==0 || !stamps.TryGetValue(id,out DateTime time)){result.Issues++; continue;}
                            long input=stats.Number(2),output=stats.Number(3),write=stats.Number(4),cache=stats.Number(5);
                            // Output already includes thinking. Fields 9 and 10 split
                            // the total into reasoning and visible output, never add both again.
                            if(input==0 && output==0 && write==0 && cache==0){result.Issues++; continue;}
                            if(!result.Includes(time))continue;
                            entry.Rows.Add(new Generation{Id=id,Date=time,Input=checked(input+write),Output=output,Cache=cache});
                        }
                        // Closing a read-only WAL connection can remove temporary
                        // -shm and -wal files it created. Compare after close.
                        if(sqlite3_close(db)!=0)throw new IOException();
                        db=IntPtr.Zero;
                        // Only reuse a consistent snapshot; changed or incomplete
                        // reads get retried, even if the next poll is manual.
                        if(result.Issues==issues && stamp==Stamp(key))entry.Stamp=stamp;
                        index[key]=entry;
                    }
                    catch(Exception){result.Issues++;}
                    finally{if(db!=IntPtr.Zero)sqlite3_close(db);}
                }
            }
            catch(Exception){result.Issues++;}
            if(unchanged && result.Issues==0 && old.Count==index.Count)return previous;
            result.Files=index.Count;
            var seen=new HashSet<string>(StringComparer.Ordinal);
            foreach(var db in index.Values)
                foreach(var row in db.Rows)
                    if(seen.Add(row.Id))result.Add(row.Date,row.Input,row.Output,row.Cache);
            return result;
        }
    }
}
