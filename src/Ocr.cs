using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using WinRT = Windows.Foundation;
using WinImaging = Windows.Graphics.Imaging;
using WinOcr = Windows.Media.Ocr;
using WinStreams = Windows.Storage.Streams;

namespace ClipVault
{
    /// <summary>Reads the text in a picture with the OCR built into Windows (offline, no install).</summary>
    public static class Ocr
    {
        /// <summary>Runs off the UI thread. Returns the text found (empty when there is none); throws with a readable message on failure.</summary>
        public static Task<string> ReadAsync(string pngPath)
        {
            return Task.Run(() => Read(pngPath));
        }

        static async Task<string> Read(string pngPath)
        {
            var engine = WinOcr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null)
                throw new InvalidOperationException("Windows has no text recognition for your languages. Add one in Settings > Time & language > Language & region (a language with \"Optical character recognition\").");

            byte[] png = File.ReadAllBytes(pngPath);
            using (var stream = new WinStreams.InMemoryRandomAccessStream())
            {
                var writer = new WinStreams.DataWriter(stream);
                writer.WriteBytes(png);
                await Wait(writer.StoreAsync());
                writer.DetachStream();
                stream.Seek(0);

                var decoder = await Wait(WinImaging.BitmapDecoder.CreateAsync(stream));
                uint w = decoder.PixelWidth, h = decoder.PixelHeight;
                // Small screenshots read much better enlarged (about 1600 px on the long side tested best: 3x on a
                // 500 px UI screenshot fixed most misread words, 4x was worse again); big pictures must fit the engine's limit.
                double max = WinOcr.OcrEngine.MaxImageDimension;
                double scale = Math.Min(4, Math.Max(1, 1600.0 / Math.Max(w, h)));
                if (Math.Max(w, h) * scale > max) scale = max / Math.Max(w, h);
                var transform = new WinImaging.BitmapTransform
                {
                    ScaledWidth = Math.Max(1u, (uint)(w * scale)),
                    ScaledHeight = Math.Max(1u, (uint)(h * scale)),
                    InterpolationMode = WinImaging.BitmapInterpolationMode.Fant
                };
                using (var bitmap = await Wait(decoder.GetSoftwareBitmapAsync(WinImaging.BitmapPixelFormat.Bgra8, WinImaging.BitmapAlphaMode.Premultiplied,
                    transform, WinImaging.ExifOrientationMode.RespectExifOrientation, WinImaging.ColorManagementMode.DoNotColorManage)))
                {
                    var result = await Wait(engine.RecognizeAsync(bitmap));
                    var sb = new StringBuilder();
                    foreach (var line in result.Lines)
                    {
                        if (sb.Length > 0) sb.Append("\r\n");
                        sb.Append(line.Text);
                    }
                    return sb.ToString();
                }
            }
        }

        // csc can't use the framework's WinRT awaiters with the per-area .winmd files, so await WinRT operations through a task.
        static Task<T> Wait<T>(WinRT.IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (o, status) =>
            {
                try
                {
                    if (status == WinRT.AsyncStatus.Completed) tcs.TrySetResult(o.GetResults());
                    else if (status == WinRT.AsyncStatus.Canceled) tcs.TrySetCanceled();
                    else tcs.TrySetException(o.ErrorCode ?? new Exception("Text recognition failed"));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            };
            return tcs.Task;
        }
    }
}
