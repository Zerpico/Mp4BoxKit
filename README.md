# Mp4BoxKit
[![nuget](https://img.shields.io/nuget/v/Mp4BoxKit.svg)](https://www.nuget.org/packages/Mp4BoxKit/)  
[![Tests](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/Zerpico/518ad0fd699b8452a77db65cb2d7565b/raw/tests-badge.json)](https://github.com/Zerpico/Mp4BoxKit/actions)
[![Coverage](https://img.shields.io/endpoint?url=https://gist.githubusercontent.com/Zerpico/518ad0fd699b8452a77db65cb2d7565b/raw/coverage-badge.json)](https://github.com/Zerpico/Mp4BoxKit/actions)  
[![CI](https://github.com/Zerpico/Mp4BoxKit/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/Zerpico/Mp4BoxKit/actions/workflows/ci.yml)
[![Release](https://github.com/Zerpico/Mp4BoxKit/actions/workflows/release.yml/badge.svg?branch=master)](https://github.com/Zerpico/Mp4BoxKit/actions/workflows/release.yml)

Простая и лёгкая .NET-библиотека для чтения, записи и инспекции MP4/fMP4. Она рассчитана на потоковую запись: вы передаёте готовые access
units и codec configuration, а на выходе получаете classic MP4-файл или
самостоятельные сегменты fragmented MP4.

Основные сценарии — H.264/H.265 видео и AAC аудио. Reader также разбирает
смешанные classic/fragmented файлы, sample tables, edit lists, структуру
боксов и границы fMP4-сегментов. Ядро библиотеки не зависит от платформы и
совместимо с AOT; FFmpeg используется только в необязательном native-тестовом
проекте.

## Что умеет библиотека

- classic MP4, включая FastStart;
- fragmented MP4 с initialization, media и index частями;
- `sidx`, `mfra/tfra`, `styp`;
- синхронный вывод или асинхронный `IFmp4SegmentSink`;
- сегментные буферы из `MemoryPool<byte>` с владением `Writer`/`Consumer`;
- H.264/H.265 NAL framing и проверку `avcC`/`hvcC`;
- AAC-LC с автоматическим `esds` или явной codec configuration;
- разбор ADTS AAC;
- unified `Mp4Reader` для classic и fragmented MP4;
- инспекцию боксов, треков, сэмплов и fMP4-сегментов.

## Поддерживаемые кодеки

#### Видео
- H.264
- H.265
- AV1
- VP8
- VP9
- MPEG-4
- MPEG2
- MJPEG (частично)

#### Аудио
- AAC
- MP3
- Opus
- AC-3
- PCM (частично `ipcm/fpcm/lpcm/sowt/twos/in24/in32`)

#### Субтитры

- tx3g
- wvtt (WebVTT, ISO/IEC 14496-30)

## Чтение MP4

```csharp
using Mp4BoxKit;

using var input = File.OpenRead("input.mp4");
var reader = new Mp4Reader(input);

while (await reader.ReadSampleAsync() is { } sample)
{
    // sample.Track, sample.Pts, sample.Dts, sample.Duration,
    // sample.Flags, sample.Data
    Console.WriteLine($"{sample.Track} {sample.Pts} {sample.Data.Length}");
}
```

Reader сам определяет, classic это файл или fragmented. `Mp4Reader.Info`
содержит brand, layout и список треков.

## Запись classic MP4

```csharp
using Mp4BoxKit;
using Mp4BoxKit.Codecs;

var avcC = AvcConfiguration.CreateFromSpsPps(sps, pps);

using var output = File.Create("video.mp4");
using var writer = new Mp4FileWriter(
    new StreamMp4Output(output),
    new Mp4FileWriterOptions { FastStart = true });

var video = writer.AddVideo(new VideoTrackOptions(
    Codec.H264,
    Width: 1280,
    Height: 720,
    TimeScale: 90_000,
    CodecConfiguration: avcC));

writer.WriteSample(
    video,
    accessUnit,
    pts: 0,
    dts: 0,
    flags: SampleFlags.KeyFrame);

writer.Complete();
```

Каждый вызов `WriteSample` должен содержать один полный access unit.
H.264/H.265 samples — это length-prefixed NAL units, а не Annex B. Для Annex B:

```csharp
writer.WriteSample(
    video,
    NalSampleConverter.FromAnnexB(annexB, Codec.H264),
    pts,
    dts,
    SampleFlags.KeyFrame);
```

## Запись fragmented MP4

```csharp
using var output = File.Create("video-fragmented.mp4");

using var writer = new Mp4FragmentedWriter(
    new StreamMp4Output(output),
    new Mp4FragmentedWriterOptions
    {
        FragmentBoundary = Fmp4FragmentBoundary.EveryKeyFrame,
        WriteSegmentIndex = true,
        WriteRandomAccessIndex = true
    });

var video = writer.AddVideo(new VideoTrackOptions(
    Codec.H264,
    Width: 1280,
    Height: 720,
    TimeScale: 90_000,
    CodecConfiguration: avcC));

writer.WriteSample(video, accessUnit, pts, dts, SampleFlags.KeyFrame);
writer.FlushFragment();
writer.Complete();
```

Для сетевой доставки вместо seekable output передайте `IFmp4SegmentSink`.
По умолчанию (`SegmentOwnership = Writer`) writer сам возвращает буфер сегмента
в пул после завершения `WriteAsync`, поэтому sink должен использовать `segment.Data`
только внутри вызова:

```csharp
sealed class SegmentSink : IFmp4SegmentSink
{
    public ValueTask WriteAsync(Fmp4Segment segment, CancellationToken ct = default)
    {
        // segment.Kind: Initialization, Media или Index
        // segment.Data валиден только во время этого вызова.
        return SendAsync(segment.Data, ct);
    }
}

await using var writer = new Mp4FragmentedWriter(
    sink,
    new Mp4FragmentedWriterOptions { WriteSegmentIndex = true });
await writer.WriteSampleAsync(video, accessUnit, pts, dts, flags, ct);
await writer.CompleteAsync(ct);
```

Если сегменты нужно хранить после возврата из sink (например, в кольцевом буфере
DASH/HLS), включите `SegmentOwnership = Consumer` и освобождайте сегменты сами:

```csharp
var options = new Mp4FragmentedWriterOptions
{
    SegmentOwnership = Fmp4SegmentOwnership.Consumer,
    SegmentBufferPool = myPool // необязательно; null => MemoryPool<byte>.Shared
};

sealed class StoreSink : IFmp4SegmentSink
{
    public ValueTask WriteAsync(Fmp4Segment segment, CancellationToken ct = default)
    {
        _store.Add(segment); // позже, когда сегмент вытеснен: segment.Dispose()
        return ValueTask.CompletedTask;
    }
}

await using var writer = new Mp4FragmentedWriter(new StoreSink(), options);
```

`Fmp4Segment` содержит `Kind`, reference track, timescale, earliest PTS, duration,
keyframe flag и sample count, а также `Data` (`ReadOnlyMemory<byte>`). Все виды
сегментов (`Initialization`, `Media`, `Index`) используют один и тот же контракт
владения. После `Dispose()` обращение к `Data` бросает `ObjectDisposedException`.

`writer.InitializationSegment` — заимствованный `ReadOnlyMemory<byte>`, валидный,
пока жив writer. Если init-сегмент нужен дольше, скопируйте байты или сохраните
доставленный в sink экземпляр `Fmp4Segment` в режиме `Consumer`.

## AAC

Для AAC-LC `esds` может быть сгенерирован из sample rate и channel count:

```csharp
var audio = writer.AddAudio(new AudioTrackOptions(
    Codec.Aac,
    Channels: 2,
    SampleRate: 48_000,
    TimeScale: 48_000));
```

Для HE-AAC/SBR/PS и других профилей передайте явную codec configuration:

```csharp
var esds = AacConfiguration.CreateEsdsFromAudioSpecificConfig(asc);
```

ADTS-фреймы можно преобразовать в raw AAC samples:

```csharp
if (!AacAdts.TryParse(frame, out _))
{
    throw new InvalidDataException("Invalid ADTS frame.");
}

var config = AacAdts.CreateEsds(frame);
var payload = AacAdts.GetPayload(frame);
writer.WriteSample(audio, payload, pts, dts, SampleFlags.KeyFrame, duration: 1024);
```

## Субтитры WebVTT

Sample WebVTT не содержит таймингов: время реплики задаётся через DTS и
`duration`, а sample хранит все реплики, видимые на этом интервале. Если реплики
пересекаются или между ними есть паузы, их удобно нарезать через
`WebVttSampleBuilder`: пересечения разбиваются на отдельные samples, а паузы
заполняются пустыми samples (`vtte`).

```csharp
var subtitles = writer.AddSubtitle(new SubtitleTrackOptions(
    Codec.WebVtt,
    CodecConfiguration: WebVttConfiguration.Create("WEBVTT\n\nSTYLE\n::cue { color: yellow }"),
    Language: Mp4Languages.Russian));

var samples = WebVttSampleBuilder.Build(new[]
{
    new WebVttTimedCue(0, 2000, new WebVttCue("Первая реплика")),
    new WebVttTimedCue(2500, 4000, new WebVttCue("Вторая", Settings: "line:0 align:start"))
});

foreach (var sample in samples)
    writer.WriteSample(subtitles, sample.Data.Span, sample.Time, sample.Time,
        duration: sample.Duration);
```

Если `CodecConfiguration` не задана, используется заголовок `WEBVTT`. Отдельный
sample можно собрать через `WebVttSample.Create(...)`, а пустой взять из
`WebVttSample.Empty`.

### Допуск перекрытия таймингов

`SubtitleTrackOptions.TimingTolerance` (для tx3g и WebVTT) убирает мелкие
перекрытия соседних реплик, из-за которых плеер на несколько миллисекунд
показывает две строки. Значение задаётся в тиках `TimeScale` трека; `0`
(по умолчанию) отключает опцию.

Допуск применяется, если у предыдущего sample была явная `duration`, а новый
sample начинается раньше её конца не больше чем на допуск. Тогда начало нового
sample сдвигается на конец предыдущего, а его конец сохраняется. Паузы и более
крупные перекрытия не меняются.

```csharp
var s = writer.AddSubtitle(new SubtitleTrackOptions(Codec.Tx3g, TimingTolerance: 50));
writer.WriteSample(s, first, 0, 0, duration: 1010);
writer.WriteSample(s, second, 1000, 1000, duration: 1000); // записывается как 1010…2000
```

Тот же параметр есть у `WebVttSampleBuilder.Build(cues, timingTolerance: 50)`.

## Инспекция MP4

```csharp
using Mp4BoxKit.Inspection;

using var input = File.OpenRead("video.mp4");
var inspection = await Mp4Inspector.InspectAsync(
    input,
    "video.mp4",
    new InspectOptions
    {
        IncludeSamples = true,
        MaxSamples = 1000
    });

Console.WriteLine(inspection.Movie.MajorBrand);
Console.WriteLine(inspection.Movie.DurationSeconds);
Console.WriteLine(inspection.Tracks.Count);
Console.WriteLine(inspection.Boxes.Count);
Console.WriteLine(inspection.Segments.Count);

var json = InspectionJson.Serialize(inspection);
```

Результат содержит вложенное дерево боксов с offset и выбранными полями,
summary треков, метаданные сэмплов, `moof + mdat` сегменты и warnings при
достижении лимитов или ошибках формата.

`Inspect(byte* data, int length, ...)` доступен для unmanaged/WASM-буфера и
не копирует входные данные. Обычный managed overload принимает
`ReadOnlyMemory<byte>` и не делает лишнюю копию для array-backed памяти.

## CLI и GUI

### CLI

```powershell
dotnet run --project src/Mp4BoxKit.Cli -- video.mp4
dotnet run --project src/Mp4BoxKit.Cli -- video.mp4 --boxes --samples --segments
dotnet run --project src/Mp4BoxKit.Cli -- video.mp4 --json out.json --csv out/
```

Флаги:

```text
--summary --boxes --samples --segments
--depth --max-boxes --max-samples --max-segments --max-input-bytes
--json --csv --boxes-csv --samples-csv --segments-csv
```

Имя собранного executable: `boxkit`.

### Браузерные GUI

NativeAOT-LLVM используется для production-демо и GitHub Pages; Blazor — для
разработки и отладки. Оба используют общий UI из `demo`.

Общие файлы браузерного UI находятся в `demo`:

```text
demo/index.html
demo/app.js
demo/styles.css
demo/runtime.js
```

NativeAOT-сборка дополнительно создаёт:

```text
demo/Mp4BoxKit.NativeWasm.js
demo/Mp4BoxKit.NativeWasm.wasm
```

Эти два сгенерированных файла игнорируются Git; UI и runtime adapter являются
исходниками.

#### NativeAOT-LLVM

Нужны .NET 10, workload `wasm-tools` и Emscripten 3.1.56. Проект использует
пакеты из `dotnet-experimental` через корневой `NuGet.Config`.

```powershell
dotnet publish src/Mp4BoxKit.NativeWasm  -c Release -r browser-wasm -o demo
```

Запуск через любой static server:


#### Blazor WASM

Blazor — вариант для разработки и отладки. Он ссылается на
`Mp4BoxKit.Inspection` напрямую и вызывает его из общего JS UI через
`[JSInvokable]`:

```powershell
dotnet run --project src/Mp4BoxKit.Blazor -c Debug
```

Открыть `http://localhost:5081`

## Сборка и тесты

```powershell
dotnet restore Mp4BoxKit.slnx
dotnet build Mp4BoxKit.slnx -c Release
dotnet test Mp4BoxKit.slnx -c Release
```
