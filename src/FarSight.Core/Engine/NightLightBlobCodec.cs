namespace FarSight.Core.Engine;

/// <summary>
/// Byte-exact Bond CompactBinary v1 codec for Windows 10/11 (incl. Build 26100 & 26300) CloudStore Night Light blobs:
/// - bluelightreductionstate (ON/OFF status)
/// - bluelightreductionsettings (Kelvin color temperature / 0-100% strength + PREVIEWING field 70 pulse)
/// Follows the empirically verified +2s MIN_MODIFIED_STEP_SECS and 50-60ms PREVIEWING pulse rules so
/// explorer.exe / Windows Settings / DWM apply strength and on/off changes immediately with zero MPO mouse lag.
/// </summary>
public static class NightLightBlobCodec
{
    public const int MinKelvin = 1200;
    public const int MaxKelvin = 6500;
    public const long MinModifiedStepSeconds = 2;

    private static readonly byte[] HeaderSig = { 0x43, 0x42, 0x01, 0x00 };

    public static int KelvinToStrengthPercent(int kelvin)
    {
        kelvin = Math.Clamp(kelvin, MinKelvin, MaxKelvin);
        double pct = (double)(MaxKelvin - kelvin) / (MaxKelvin - MinKelvin) * 100.0;
        return Math.Clamp((int)Math.Round(pct), 0, 100);
    }

    public static int StrengthPercentToKelvin(int strengthPercent)
    {
        strengthPercent = Math.Clamp(strengthPercent, 0, 100);
        double k = MaxKelvin - (strengthPercent / 100.0) * (MaxKelvin - MinKelvin);
        return Math.Clamp((int)Math.Round(k), MinKelvin, MaxKelvin);
    }

    public static bool TryDecodeEnabled(byte[]? stateBlob, out bool isEnabled)
    {
        isEnabled = false;
        if (stateBlob == null || stateBlob.Length < 25) return false;

        int inner = FindSecondHeader(stateBlob);
        if (inner < 0 || inner + 5 >= stateBlob.Length) return false;

        isEnabled = stateBlob[inner + 4] == 0x10 && stateBlob[inner + 5] == 0x00;
        return true;
    }

    public static byte[]? PatchEnabled(byte[]? stateBlob, bool enable, long unixNowSeconds, long minPreviousTs = 0)
    {
        if (stateBlob == null || stateBlob.Length < 25) return null;

        int inner = FindSecondHeader(stateBlob);
        if (inner < 1 || inner + 5 >= stateBlob.Length) return null;

        bool currentlyEnabled = stateBlob[inner + 4] == 0x10 && stateBlob[inner + 5] == 0x00;
        var list = new List<byte>(stateBlob);

        if (enable && !currentlyEnabled)
        {
            list.Insert(inner + 4, 0x10);
            list.Insert(inner + 5, 0x00);
            list[inner - 1] = (byte)(list[inner - 1] + 2);
        }
        else if (!enable && currentlyEnabled)
        {
            list.RemoveRange(inner + 4, 2);
            if (list[inner - 1] >= 2)
            {
                list[inner - 1] = (byte)(list[inner - 1] - 2);
            }
        }

        var result = list.ToArray();
        BumpTimestampInPlace(result, unixNowSeconds, minPreviousTs);
        return result;
    }

    public static bool TryDecodeKelvin(byte[]? settingsBlob, out int kelvin)
    {
        kelvin = MaxKelvin;
        if (settingsBlob == null || settingsBlob.Length < 24) return false;

        int idx = FindKelvinMarker(settingsBlob);
        if (idx < 0) return false;

        int loByte = settingsBlob[idx + 2];
        int hiByte = settingsBlob[idx + 3];
        int lo = Math.Max(0, (loByte - 0x80) / 2);
        int hi = hiByte * 64;
        kelvin = Math.Clamp(hi + lo, MinKelvin, MaxKelvin);
        return true;
    }

    public static bool IsPreviewing(byte[]? settingsBlob)
    {
        if (settingsBlob == null || settingsBlob.Length < 24) return false;
        int inner = FindSecondHeader(settingsBlob);
        if (inner < 1) return false;
        int innerLen = settingsBlob[inner - 1];
        int innerStop = Math.Min(settingsBlob.Length - 1, inner + innerLen - 1);
        return FindPreviewMarker(settingsBlob, inner, innerStop) >= 0;
    }

    public static byte[]? PatchKelvin(
        byte[]? settingsBlob,
        int kelvin,
        long unixNowSeconds,
        bool previewing = false,
        long minPreviousTs = 0)
    {
        if (settingsBlob == null || settingsBlob.Length < 24) return null;

        kelvin = Math.Clamp(kelvin, MinKelvin, MaxKelvin);
        int inner = FindSecondHeader(settingsBlob);
        if (inner < 1) return null;

        int innerLen = settingsBlob[inner - 1];
        int innerStop = inner + innerLen - 1;
        if (innerStop >= settingsBlob.Length) return null;

        int kIdx = FindKelvinMarker(settingsBlob);
        if (kIdx < 0) return null;

        var list = new List<byte>(settingsBlob);
        list[kIdx + 2] = (byte)(((kelvin & 0x3F) * 2) + 0x80);
        list[kIdx + 3] = (byte)(kelvin >> 6);

        // Bond field 70 (0x46), type Bool (0x02) => header 0xC2, id 0x46, value 0x01
        int prevIdx = FindPreviewMarker(settingsBlob, inner, innerStop);
        if (previewing && prevIdx < 0)
        {
            list.InsertRange(innerStop, new byte[] { 0xC2, 0x46, 0x01 });
            list[inner - 1] = (byte)(list[inner - 1] + 3);
        }
        else if (!previewing && prevIdx >= 0)
        {
            list.RemoveRange(prevIdx, 3);
            if (list[inner - 1] >= 3)
            {
                list[inner - 1] = (byte)(list[inner - 1] - 3);
            }
        }

        var result = list.ToArray();
        BumpTimestampInPlace(result, unixNowSeconds, minPreviousTs);
        return result;
    }

    public static long ReadTimestamp(byte[] blob)
    {
        if (blob.Length < 15 || blob[8] != 0x2A || blob[9] != 0x06) return 0;
        long val = 0;
        for (int i = 0; i < 5; i++)
        {
            val |= (long)(blob[10 + i] & 0x7F) << (7 * i);
        }
        return val;
    }

    private static void BumpTimestampInPlace(byte[] blob, long unixNowSeconds, long minPreviousTs)
    {
        if (blob.Length < 15 || blob[8] != 0x2A || blob[9] != 0x06) return;
        long existing = Math.Max(ReadTimestamp(blob), minPreviousTs);
        long ts = Math.Max(unixNowSeconds, existing + MinModifiedStepSeconds);
        blob[10] = (byte)((ts & 0x7F) | 0x80);
        blob[11] = (byte)(((ts >> 7) & 0x7F) | 0x80);
        blob[12] = (byte)(((ts >> 14) & 0x7F) | 0x80);
        blob[13] = (byte)(((ts >> 21) & 0x7F) | 0x80);
        blob[14] = (byte)(ts >> 28);
    }

    private static int FindSecondHeader(byte[] blob)
    {
        for (int i = 15; i <= blob.Length - HeaderSig.Length; i++)
        {
            if (blob[i] == HeaderSig[0] &&
                blob[i + 1] == HeaderSig[1] &&
                blob[i + 2] == HeaderSig[2] &&
                blob[i + 3] == HeaderSig[3])
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindKelvinMarker(byte[] blob)
    {
        for (int i = 20; i < blob.Length - 3; i++)
        {
            if (blob[i] == 0xCF && blob[i + 1] == 0x28)
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindPreviewMarker(byte[] blob, int start, int stopExclusive)
    {
        for (int i = start; i <= stopExclusive - 3; i++)
        {
            if (blob[i] == 0xC2 && blob[i + 1] == 0x46)
            {
                return i;
            }
        }
        return -1;
    }
}
