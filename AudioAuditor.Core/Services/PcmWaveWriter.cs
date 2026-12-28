using System.Buffers.Binary;
using System.Text;
using NAudio.Wave;

namespace AudioQualityChecker.Services;

internal static class PcmWaveWriter
{
    internal static async Task WriteAsync(WaveStream pcm, string target, CancellationToken token, string? metadataSource = null)
    {
        long length = pcm.Length;
        int channels = pcm.WaveFormat.Channels, rate = pcm.WaveFormat.SampleRate;
        if (pcm.WaveFormat.BitsPerSample != 24 || length % (channels * 3) != 0) throw new InvalidDataException("Expected complete signed 24-bit PCM frames.");
        // RF64 avoids RIFF's 4 GiB limit for long multichannel recordings.
        string[] labels = pcm is TrueHdWaveStream trueHd ? trueHd.Report.ChannelLabels : Array.Empty<string>();
        (int[] order, uint mask) = ChannelOrder(labels, channels);
        byte[] tags = Array.Empty<byte>();
        if (metadataSource != null && !TrueHdAudio.IsRaw(metadataSource))
        {
            var id3 = new TagLib.Id3v2.Tag();
            try
            {
                using var original = TagLib.File.Create(metadataSource);
                TagFields.Of(original).CopyTo(id3, overwrite: true);
            }
            catch (TagLib.UnsupportedFormatException)
            {
                var fields = await TrueHdAudio.GetContainerTagsAsync(metadataSource, (pcm as TrueHdWaveStream)?.Report.TrackIndex, token).ConfigureAwait(false);
                id3.Title = fields.GetValueOrDefault("title"); id3.Album = fields.GetValueOrDefault("album");
                id3.Comment = fields.GetValueOrDefault("comment"); id3.Copyright = fields.GetValueOrDefault("copyright");
                if (fields.TryGetValue("artist", out var artist)) id3.Performers = new[] { artist };
                if (fields.TryGetValue("album_artist", out var albumArtist)) id3.AlbumArtists = new[] { albumArtist };
                if (fields.TryGetValue("genre", out var genre)) id3.Genres = new[] { genre };
                if (fields.TryGetValue("composer", out var composer)) id3.Composers = new[] { composer };
                if (fields.TryGetValue("date", out var date) && date.Length >= 4 && uint.TryParse(date.AsSpan(0, 4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint year)) id3.Year = year;
            }
            if (!id3.IsEmpty) tags = id3.Render().Data;
        }
        byte[] header = new byte[104 + (tags.Length == 0 ? 0 : 8 + tags.Length + (tags.Length & 1))];
        using (var memory = new MemoryStream(header))
        using (var writer = new BinaryWriter(memory, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write("RF64"u8); writer.Write(uint.MaxValue); writer.Write("WAVEds64"u8); writer.Write(28);
            writer.Write(checked((ulong)(length + header.Length - 8 + (length & 1)))); writer.Write((ulong)length);
            writer.Write((ulong)(length / (channels * 3))); writer.Write(0);
            writer.Write("fmt "u8); writer.Write(40); writer.Write((ushort)0xfffe); writer.Write((ushort)channels);
            writer.Write(rate); writer.Write(checked(rate * channels * 3)); writer.Write((ushort)(channels * 3)); writer.Write((ushort)24);
            writer.Write((ushort)22); writer.Write((ushort)24); writer.Write(mask);
            writer.Write(new Guid("00000001-0000-0010-8000-00aa00389b71").ToByteArray());
            if (tags.Length > 0)
            {
                writer.Write("ID3 "u8); writer.Write(tags.Length); writer.Write(tags);
                if ((tags.Length & 1) != 0) writer.Write((byte)0);
            }
            writer.Write("data"u8); writer.Write(uint.MaxValue);
        }
        await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await output.WriteAsync(header, token).ConfigureAwait(false);
        pcm.Position = 0;
        if (order.SequenceEqual(Enumerable.Range(0, channels)))
            await pcm.CopyToAsync(output, 65536, token).ConfigureAwait(false);
        else
        {
            byte[] input = new byte[4096 * channels * 3], reordered = new byte[input.Length];
            int count;
            while ((count = await pcm.ReadAsync(input, token).ConfigureAwait(false)) > 0)
            {
                if (count % (channels * 3) != 0) throw new InvalidDataException("Incomplete PCM frame.");
                for (int frame = 0; frame < count / (channels * 3); frame++)
                    for (int channel = 0; channel < channels; channel++)
                        input.AsSpan((frame * channels + order[channel]) * 3, 3).CopyTo(reordered.AsSpan((frame * channels + channel) * 3, 3));
                await output.WriteAsync(reordered.AsMemory(0, count), token).ConfigureAwait(false);
            }
        }
        if ((length & 1) != 0) await output.WriteAsync(new byte[1], token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    internal static (int[] Order, uint Mask) ChannelOrder(IReadOnlyList<string> labels, int channels)
    {
        string[] wave = { "L", "R", "C", "LFE", "Lb", "Rb", "Lsc", "Rsc", "Cb", "Ls", "Rs", "Tc", "Tfl", "Tfc", "Tfr", "Tbl", "Tbc", "Tbr" };
        if (labels.Count != channels || labels.Distinct().Count() != channels || labels.Any(l => !wave.Contains(l)))
            return (Enumerable.Range(0, channels).ToArray(), 0);
        int[] order = Enumerable.Range(0, channels).OrderBy(i => Array.IndexOf(wave, labels[i])).ToArray();
        uint mask = 0;
        foreach (string label in labels) mask |= 1u << Array.IndexOf(wave, label);
        return (order, mask);
    }
}
