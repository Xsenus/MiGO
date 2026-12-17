using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MiGO.Api.Tests;

// Только тестовый кодек. Tenant/subject/admission в будущем получаются от доверенной authority;
// эти байты не удостоверяют код доступа и не создают путь исполнения.
internal static class HoldReplacementIntentV1
{
    internal const string Operation="hold_replace";
    private static ReadOnlySpan<byte> KeyDomain=>"migo/hold-replace/key/v1\0"u8;
    private static ReadOnlySpan<byte> IntentDomain=>"migo/hold-replace/intent/v1\0"u8;
    private static readonly long Epoch=DateTimeOffset.UnixEpoch.UtcTicks;

    internal readonly record struct Scope(Guid Tenant,Guid Subject,Guid Venue,Guid Admission)
    {
        internal bool Valid=>Tenant!=Guid.Empty&&Subject!=Guid.Empty&&Venue!=Guid.Empty&&Admission!=Guid.Empty;
    }

    internal readonly record struct Resource(Guid Id,int Before,int After)
    {
        internal bool Valid=>Id!=Guid.Empty&&Before is >=0 and <=86400&&After is >=0 and <=86400;
    }

    internal readonly record struct Demand(Scope Scope,Resource Court,Resource Coach,DateTimeOffset Start,DateTimeOffset End);

    // Одинаковый digest не объединяет tenant/subject: уникальность живёт отдельно в typed receipt scope.
    internal static byte[]? KeyDigest(string? key)=>KeyFrame(key)is { } bytes?SHA256.HashData(bytes):null;

    internal static byte[]? KeyFrame(string? key)
    {
        if(key is not {Length:>=1 and <=64}||key.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-'&&c!='_'))
            return null;
        var bytes=new byte[KeyDomain.Length+key.Length];
        KeyDomain.CopyTo(bytes);
        Encoding.ASCII.GetBytes(key.AsSpan(),bytes.AsSpan(KeyDomain.Length));
        return bytes;
    }

    internal static byte[]? Fingerprint(Demand intent)=>IntentFrame(intent)is { } bytes?SHA256.HashData(bytes):null;

    internal static byte[]? IntentFrame(Demand intent)
    {
        var scope=intent.Scope;
        var lo=intent.Start.UtcTicks;
        var hi=intent.End.UtcTicks;
        if(!scope.Valid||!intent.Court.Valid||!intent.Coach.Valid||intent.Court.Id==intent.Coach.Id||
           lo%10!=0||hi%10!=0||lo>=hi)
            return null;

        // UTC half-open game и каждое из двух padded окон должны помещаться в поддерживаемый CLR диапазон.
        // До Npgsql/SQL: ни округления 100 ns, ни переполнения, ни интерпретации local/daylight time.
        const long ticksInSecond=TimeSpan.TicksPerSecond;
        if(lo-Math.Max(intent.Court.Before,intent.Coach.Before)*ticksInSecond<=DateTime.MinValue.Ticks||
           hi+Math.Max(intent.Court.After,intent.Coach.After)*ticksInSecond>=DateTime.MaxValue.Ticks)
            return null;

        var bytes=new byte[IntentDomain.Length+6*16+2*8+4*4];
        IntentDomain.CopyTo(bytes);
        var tail=bytes.AsSpan(IntentDomain.Length);
        // RFC byte order совпадает с pg_catalog.uuid_send, не mixed-endian default Guid.ToByteArray.
        GuidBytes(ref tail,scope.Tenant);
        GuidBytes(ref tail,scope.Subject);
        GuidBytes(ref tail,scope.Venue);
        GuidBytes(ref tail,scope.Admission);
        GuidBytes(ref tail,intent.Court.Id);
        GuidBytes(ref tail,intent.Coach.Id);
        // Signed Unix µs в big-endian. PostgreSQL timestamptz_send использует другую эпоху (2000) и здесь не берётся.
        BinaryPrimitives.WriteInt64BigEndian(tail,(lo-Epoch)/10);
        BinaryPrimitives.WriteInt64BigEndian(tail[8..],(hi-Epoch)/10);
        BinaryPrimitives.WriteInt32BigEndian(tail[16..],intent.Court.Before);
        BinaryPrimitives.WriteInt32BigEndian(tail[20..],intent.Court.After);
        BinaryPrimitives.WriteInt32BigEndian(tail[24..],intent.Coach.Before);
        BinaryPrimitives.WriteInt32BigEndian(tail[28..],intent.Coach.After);
        return bytes;
    }

    private static void GuidBytes(ref Span<byte> target,Guid id)
    {
        if(!id.TryWriteBytes(target[..16],bigEndian:true,out var bytes)||bytes!=16)
            throw new InvalidOperationException("Не записан фиксированный UUID canonical intent.");
        target=target[16..];
    }
}
