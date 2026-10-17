using log4net;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EQLogParser
{
  internal class LogReader(ILogProcessor logProcessor, string fileName, int minBack = 0)
    : IDisposable
  {
    private readonly BlockingCollection<LogReaderItem> _lines = new(new ConcurrentQueue<LogReaderItem>(), 100000);
    private static readonly ILog Log = LogManager.GetLogger(MethodBase.GetCurrentMethod()?.DeclaringType);
    private static ReadOnlySpan<char> LoadingMsg => "LOADING, PLEASE WAIT...";
    private static ReadOnlySpan<char> WelcomeMsg => "Welcome to EverQuest!";
    private const int BufferSize = 147456;
    private CancellationTokenSource _cts = new();
    private StreamReader _reader;
    private FileStream _fs;
    private FileSystemWatcher _watcher;
    private long _initSize;
    private long _currentPos;

    /*
     * Which FILE this reader's handle belongs to, and how long that file was the last time the tail looked at it. The
     * monitor loop asks the NAME who it is now: a rename takes the file away under an open handle and the followed file
     * never shrinks, so length alone cannot see a rollover (LogFollow explains the whole rule and what each answer
     * costs).
     */
    private long _followedCreatedUtcTicks = LogFollow.NoIdentity;
    private long _followedLength;

    private long _nextUpdateThreshold;
    private double _lastParsedTime;
    private bool _fileDeleted;
    private bool _waiting = true;
    private bool _ready;
    private bool _invalid;

    public string FileName { get; } = fileName;
    public IDisposable GetProcessor() => logProcessor;
    public bool IsWaiting() => _waiting;
    public bool IsInValid() => _invalid;

    /// <summary>
    /// Starts the asynchronous log reading process.
    /// </summary>
    public async Task StartAsync()
    {
      if (await WhenFileExistsAsync())
      {
        logProcessor.LinkTo(_lines);
        LogArchiveManager.QueueFileArchiveAsync(this);
      }

      try
      {
        await ReadFileAsync();
      }
      catch (Exception ex)
      {
        Log.Error($"Error Loading File: {FileName}. Re-open or toggle Triggers to try again.", ex);
      }
      finally
      {
        await CleanupStreamsAsync();

        if (_watcher != null)
        {
          _watcher.EnableRaisingEvents = false;
          _watcher.Dispose();
          _watcher = null;
        }

        _cts?.Dispose();
        _cts = null;
        logProcessor?.Dispose();
        logProcessor = null;
        _invalid = true;
      }
    }

    /// <summary>
    /// Gets the current reading progress as a percentage.
    /// </summary>
    public double GetProgress()
    {
      if (!_ready)
      {
        return 0.0;
      }

      if (_initSize == 0)
      {
        return 100.0;
      }

      return _currentPos / (double)_initSize * 100;
    }

    private async Task ReadFileAsync()
    {
      string line;
      string previous = null;

      try
      {
        _fs = new FileStream(
          path: FileName,
          options: new FileStreamOptions
          {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = BufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
          });

        _initSize = _fs.Length;
        _nextUpdateThreshold = _initSize / 50;

        if (minBack == 0)
        {
          _fs.Seek(0, SeekOrigin.End);
        }

        var minDate = DateTime.MinValue;
        double beginTime = 0;

        if (minBack > 0)
        {
          minDate = DateTime.Now.AddMinutes(-minBack);
          beginTime = DateUtil.ToDotNetSeconds(minDate);
        }

        // Record the identity of the file this handle opened, before the tail ever asks the name who it is now.
        _followedCreatedUtcTicks = HandleIdentityOf(_fs);
        _followedLength = _fs.Length;

        _reader = FileUtil.GetStreamReader(_fs, beginTime);
        SearchLinear(_reader, minDate);

        _ready = true;
        _currentPos = _fs.Position;
        var bytesRead = _fs.Position;

        // date is now valid so read every line
        while ((line = await _reader.ReadLineAsync(_cts.Token)) != null)
        {
          if (_cts.IsCancellationRequested)
          {
            throw new TaskCanceledException();
          }

          // update progress during initial load
          bytesRead += Encoding.UTF8.GetByteCount(line) + 2;
          if (bytesRead >= _nextUpdateThreshold)
          {
            _currentPos = _fs.Position;
            _nextUpdateThreshold += _initSize / 50; // 2% of InitSize
          }
          else if (_initSize - bytesRead < 10000)
          {
            _currentPos = _fs.Position;
          }
          else if (_fs.Position == _fs.Length)
          {
            _currentPos = _fs.Position;
          }

          HandleLine(line, ref previous);
        }
      }
      catch (TaskCanceledException)
      {
        return;
      }
      catch (FileNotFoundException)
      {
        Log.Warn($"File Not Available: {FileName}");
      }
      catch (Exception ex)
      {
        Log.Error($"Error Loading File: {FileName}. Re-open or toggle Triggers to try again.", ex);
        return;
      }

      if (Path.GetDirectoryName(FileName) is { } directory)
      {
        _watcher = new FileSystemWatcher(directory)
        {
          /*
           * Only Deleted and Renamed below are read, so ask for nothing else. The default filter also queues a LastWrite
           * notification for every append — thousands of events a second in a live raid log, all of them discarded — into
           * a buffer whose default is 8 KB; an overflowed watcher stops reporting for the rest of its life, and the event
           * it then eats is the one this class needs. A missed Renamed used to mean tailing yesterday's rolled-away file
           * until the app restarted, which is why the poll also asks the name directly (see LogFollow).
           */
          NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName,
          InternalBufferSize = 64 * 1024
        };
        _watcher.Error += (_, args) => Log.Warn($"Directory watcher faulted for {directory}: "
                                               + $"{args.GetException()?.Message}. Rollover now rides on the poll alone.");
        _watcher.Deleted += (_, args) =>
        {
          if (args?.FullPath == FileName)
          {
            _fileDeleted = true;
          }
        };

        _watcher.Renamed += (_, args) =>
        {
          if (args?.OldFullPath == FileName || args?.FullPath == FileName)
          {
            _fileDeleted = true;
          }
        };

        _watcher.EnableRaisingEvents = true;
      }

      // continue reading for new updates
      while (_reader != null)
      {
        _waiting = false;

        try
        {
          /*
           * Deleted, rewritten, or simply no longer the file this handle opened. The last of those is the midnight case:
           * the followed file sits complete and unread-to while a new one takes its name, and neither the length test nor
           * the watcher can be trusted to say so, so one stat per poll asks the name directly.
           *
           * Only Reopen acts here. A name that reports nothing (WaitForFile) does NOT close a working stream —
           * a false-negative stat would stop a healthy tail, which is the failure this whole change is about — and waiting
           * for a file to appear is already what ReOpenAsync/WhenFileExistsAsync do on the watcher's own word.
           */
          if (_fileDeleted || LogFollow.DecideFor(_followedCreatedUtcTicks, NameIdentityOf(FileName), _followedLength,
                _fs.Length) is LogFollowDecision.Reopen)
          {
            _fileDeleted = false;
            previous = await ReOpenAsync(previous).ConfigureAwait(false);
            continue;
          }

          // Sampled after the decision: a file that only ever grew must never look rewritten to the next pass.
          _followedLength = _fs.Length;

          if (_cts == null || _cts.IsCancellationRequested)
          {
            // stop
            break;
          }

          while ((line = await _reader.ReadLineAsync(_cts.Token)) != null)
          {
            HandleLine(line, ref previous, true);
          }

          await Task.Delay(200, _cts.Token);
        }
        catch (TaskCanceledException)
        {
          // stop
          break;
        }
        catch (Exception)
        {
          previous = await ReOpenAsync(previous).ConfigureAwait(false);
        }
      }
    }

    private void HandleLine(string theLine, ref string previous, bool monitor = false)
    {
      if (theLine.Length > 28)
      {
        var lineSpan = theLine.AsSpan();
        if (previous == null || !lineSpan.Slice(1, 24).SequenceEqual(previous.AsSpan(1, 24)))
        {
          var dateTime = DateUtil.ParseStandardDate(theLine);
          if (dateTime == DateTime.MinValue)
          {
            return;
          }

          _lastParsedTime = DateUtil.ToDotNetSeconds(dateTime);
        }

        if (_cts.Token.IsCancellationRequested)
        {
          throw new TaskCanceledException();
        }

        // if zoning during monitor try to archive
        if (monitor && lineSpan.Length > 27)
        {
          var rest = lineSpan[27..];
          if (rest.StartsWith(LoadingMsg, StringComparison.OrdinalIgnoreCase) ||
              rest.StartsWith(WelcomeMsg, StringComparison.OrdinalIgnoreCase))
          {
            LogArchiveManager.QueueFileArchiveAsync(this);
          }
        }

        _lines.Add(new(theLine, _lastParsedTime, monitor), _cts.Token);
        previous = theLine;
      }
    }

    private void SearchLinear(StreamReader reader, DateTime minDate)
    {
      if (minDate != DateTime.MinValue)
      {
        while (reader.ReadLine() is { } line)
        {
          var dateTime = DateUtil.ParseStandardDate(line);
          if (dateTime == DateTime.MinValue)
          {
            continue;
          }

          if (dateTime >= minDate)
          {
            string previous = null;
            HandleLine(line, ref previous);
            break;
          }
        }
      }
    }

    private async Task<bool> WhenFileExistsAsync()
    {
      while (true)
      {
        _waiting = true;

        try
        {
          if (_cts.IsCancellationRequested)
          {
            return false;
          }

          if (File.Exists(FileName))
          {
            return true;
          }

          await Task.Delay(1000, _cts.Token);
        }
        catch (Exception ex) when (ex is TaskCanceledException or ObjectDisposedException)
        {
          return false;
        }
      }
    }

    private async Task<string> ReOpenAsync(string previous)
    {
      // On a rename the old handle is still valid and may hold lines from this poll interval; drain it BEFORE the new
      // file reaches the parser so both sides arrive in file order. A truncate has nothing left to drain.
      var shortened = false;
      var oldAvailable = _fs is not null;
      try
      {
        if (_fs is not null)
        {
          shortened = _fs.Length < _followedLength;
        }
      }
      catch (Exception ex) when (ex is IOException or ObjectDisposedException)
      {
        // This can itself be the I/O error that sent us here. Do not ask the broken handle twice: recover at the
        // replacement's tail rather than letting the reopen throw again and stop the monitor permanently.
        oldAvailable = false;
      }

      var drained = false;
      if (!shortened && oldAvailable && _reader is not null)
      {
        try
        {
          string line;
          while ((line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false)) is not null)
          {
            HandleLine(line, ref previous, true);
          }

          drained = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
          // A broken old stream cannot prove which bytes were processed. Preserve the historical seek-to-end fallback
          // instead of using its buffered FileStream.Position to skip or replay a line in the replacement.
          Log.Warn($"Could not drain the old log before reopening {FileName}", ex);
        }
      }

      await Task.Delay(100, _cts.Token).ConfigureAwait(false);
      if (!await WhenFileExistsAsync().ConfigureAwait(false))
      {
        return previous;
      }

      FileStream next = null;
      try
      {
        next = new FileStream(
          path: FileName,
          options: new FileStreamOptions
          {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = BufferSize,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan
          });

        // A new file object can be an exact copy of the old one, so identity says WHEN to reopen and never that the content
        // is new. Cut on the last shared complete line; a fresh daily file differs on its first line and starts at zero.
        var shared = shortened ? 0L : drained && _fs is not null
          ? await LogFollowPrefix.SharedLineEndAsync(_fs, next, _fs.Position, _cts.Token).ConfigureAwait(false)
          : (long?)next.Length;
        if (shared is null)
        {
          // Identical so far with no complete shared line: the replacement's first line has not landed yet. Replay from zero
          // would double-count and seeking to its end could drop lines, so keep the old handle; the next poll asks again.
          Log.Debug($"Reopen of {FileName} deferred: no shared complete line with the drained file yet.");

          return previous;
        }

        next.Seek(shared.Value, SeekOrigin.Begin);
        var reader = FileUtil.GetStreamReader(next);
        await CleanupStreamsAsync().ConfigureAwait(false);
        _fs = next;
        _reader = reader;
        next = null;
        _currentPos = _fs.Position;
        _followedCreatedUtcTicks = HandleIdentityOf(_fs);
        _followedLength = _fs.Length;
        _fileDeleted = false;
      }
      finally
      {
        if (next is not null)
        {
          await next.DisposeAsync().ConfigureAwait(false);
        }
      }

      return previous;
    }

    /* Stamp the actual opened handle, not the name: a rename between Open and stat must not label the old handle new. */
    private static long HandleIdentityOf(FileStream stream)
    {
      try
      {
        return File.GetCreationTimeUtc(stream.SafeFileHandle).Ticks;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
      {
        return LogFollow.UnknownIdentity;
      }
    }

    /*
     * The cheap id of the file standing at a name: its creation stamp, from one GetFileAttributesEx. null means nothing
     * is there; LogFollow.UnknownIdentity means the question could not be asked (and buys no decision).
     */
    private static long? NameIdentityOf(string path)
    {
      try
      {
        var info = new FileInfo(path);
        return info.Exists ? info.CreationTimeUtc.Ticks : (long?)null;
      }
      catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
      {
        return LogFollow.UnknownIdentity;
      }
    }

    private async Task CleanupStreamsAsync()
    {
      _reader?.Dispose();
      _reader = null;

      if (_fs != null)
      {
        await _fs.DisposeAsync();
        _fs = null;
      }
    }

    #region IDisposable Support
    private bool _disposedValue; // To detect redundant calls

    protected virtual void Dispose(bool disposing)
    {
      if (!_disposedValue)
      {
        if (_watcher != null)
        {
          _watcher.EnableRaisingEvents = false;
          _watcher.Dispose();
          _watcher = null;
        }

        _cts?.Cancel();

        if (!_lines.IsCompleted)
        {
          _lines.CompleteAdding();
        }

        logProcessor?.Dispose();
        logProcessor = null;
        _invalid = true;
        _disposedValue = true;
      }
    }

    // This code added to correctly implement the disposable pattern.
    public void Dispose()
    {
      // Do not change this code. Put cleanup code in Dispose(bool disposing) above.
      Dispose(true);
      // TODO: uncomment the following line if the finalizer is overridden above.
      GC.SuppressFinalize(this);
    }
    #endregion
  }

  public readonly record struct LogReaderItem(string Line, double Ts, bool IsMonitor);

  internal interface ILogProcessor : IDisposable
  {
    public void LinkTo(BlockingCollection<LogReaderItem> collection);
  }
}
