using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Text;

namespace Jellyfin.Plugin.LiveSubtitles.Services;

/// <summary>
/// Has a language model write text with llama.cpp, on the processor. It calls the library itself, because the .NET wrappers bring
/// newer versions of libraries that Jellyfin has already loaded. The layouts below belong to the files in "runtimes/translate"
/// (from LLamaSharp.Backend.Cpu 1.1.2) and have to be checked again when those change.
/// </summary>
public sealed class LanguageModel : IDisposable
{
    private const string Library = "live-subtitles-llama";

    /// <summary>How many texts it can work on together.</summary>
    public const int AtOnce = 4;

    /// <summary>The longest text with its instruction and answer, in pieces of words.</summary>
    private const int Context = 640;
    private const int LongestText = 160;
    private const int LongestBatch = 1024;

    private static readonly Lock LoadLock = new();
    private static readonly LogCallback Quiet = (_, _, _) => { };
    private static nint _library;

    private readonly nint _model;
    private readonly nint _context;
    private readonly nint _vocabulary;
    private readonly nint _memory;
    private readonly Batch _batch;
    private readonly float[] _scores;
    private string? _instruction;
    private int _instructionLength;

    /// <param name="path">The model's file.</param>
    /// <param name="threads">How many processor threads to use.</param>
    /// <param name="libraryFolder">The folder that holds "runtimes".</param>
    public LanguageModel(string path, int threads, string libraryFolder)
    {
        Load(libraryFolder);
        var model = llama_model_default_params();
        model.GpuLayers = 0;
        _model = llama_model_load_from_file(path, model);
        if (_model == 0)
        {
            throw new InvalidDataException("The translation model can't be read.");
        }

        var context = llama_context_default_params();
        context.Length = Context * AtOnce;
        context.Batch = LongestBatch;
        context.Sequences = AtOnce;
        context.Threads = threads;
        context.BatchThreads = threads;
        _context = llama_init_from_model(_model, context);
        if (_context == 0)
        {
            llama_model_free(_model);
            throw new InvalidOperationException("There isn't enough memory for the translation model.");
        }

        _vocabulary = llama_model_get_vocab(_model);
        _memory = llama_get_memory(_context);
        _batch = llama_batch_init(LongestBatch, 0, 1);
        _scores = new float[llama_vocab_n_tokens(_vocabulary)];
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LogCallback(int level, nint text, nint data);

    /// <summary>Gets a value indicating whether this processor can do it. Without AVX2 it would be about 15 times slower, which is of no use to anyone.</summary>
    public static bool Supported => (Avx2.IsSupported && Fma.IsSupported && Bmi2.IsSupported) || System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported;

    /// <summary>
    /// What the model answers to each of up to <see cref="AtOnce"/> texts, always choosing the likeliest word. Together they take
    /// much less time than one after the other. Null for a text that is too long, or an answer that doesn't stop.
    /// </summary>
    /// <param name="instruction">What comes before each text. Its work is kept for the next ones with the same one.</param>
    /// <param name="texts">The texts. Special words of the model in them count as plain text.</param>
    /// <param name="ending">What comes after each text.</param>
    /// <param name="cancellationToken">Stops it between two words.</param>
    public string?[] Write(string instruction, IReadOnlyList<string> texts, string ending, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(texts.Count, AtOnce);
        if (_instruction != instruction)
        {
            _instruction = null;
            llama_memory_seq_rm(_memory, -1, -1, -1);
            var head = Tokens(instruction, true);
            for (var i = 0; i < AtOnce; i++)
            {
                Read(head.Select((t, at) => (t, at, i, false)).ToList());
            }

            _instructionLength = head.Length;
            _instruction = instruction;
        }

        var close = Tokens(ending, true);
        var answers = new string?[texts.Count];
        var written = new List<byte>[texts.Count];
        var lengths = new int[texts.Count];
        var most = new int[texts.Count];
        var active = new List<int>();
        var batch = new List<(int Token, int At, int Sequence, bool Last)>();
        for (var i = 0; i < texts.Count; i++)
        {
            llama_memory_seq_rm(_memory, i, _instructionLength, -1);
            var body = Tokens(texts[i], false);
            if (body.Length is 0 or > LongestText)
            {
                continue;
            }

            body = [.. body, .. close];
            batch.AddRange(body.Select((t, at) => (t, _instructionLength + at, i, at == body.Length - 1)));
            written[i] = [];
            lengths[i] = _instructionLength + body.Length;
            most[i] = Math.Min((body.Length * 3) + 24, Context - lengths[i] - 1);
            active.Add(i);
        }

        var piece = new byte[256];
        while (active.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var places = Read(batch);
            batch.Clear();
            foreach (var (i, place) in active.Zip(places).ToList())
            {
                Marshal.Copy(llama_get_logits_ith(_context, place), _scores, 0, _scores.Length);
                var next = 0;
                for (var word = 1; word < _scores.Length; word++)
                {
                    next = _scores[word] > _scores[next] ? word : next;
                }

                if (llama_vocab_is_eog(_vocabulary, next))
                {
                    answers[i] = Encoding.UTF8.GetString([.. written[i]]);
                    active.Remove(i);
                }
                else if (most[i]-- <= 0)
                {
                    active.Remove(i); // it doesn't stop, so it's no translation
                }
                else
                {
                    var length = llama_token_to_piece(_vocabulary, next, piece, piece.Length, 0, false);
                    written[i].AddRange(piece[..Math.Max(0, length)]);
                    batch.Add((next, lengths[i]++, i, true));
                }
            }
        }

        return answers;
    }

    public void Dispose()
    {
        llama_free(_context);
        llama_model_free(_model);
        llama_batch_free(_batch);
    }

    private int[] Tokens(string text, bool special)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var tokens = new int[bytes.Length + 8];
        var count = llama_tokenize(_vocabulary, bytes, bytes.Length, tokens, tokens.Length, false, special);
        return count >= 0 ? tokens[..count] : throw new InvalidOperationException("The text can't be read by the translation model.");
    }

    /// <summary>Has the model read these. Returns the places in the last batch of those marked as last.</summary>
    private List<int> Read(IReadOnlyList<(int Token, int At, int Sequence, bool Last)> tokens)
    {
        List<int> places = [];
        for (var i = 0; i < tokens.Count; i++)
        {
            var (token, at, sequence, last) = tokens[i];
            Marshal.WriteInt32(_batch.Tokens, i * 4, token);
            Marshal.WriteInt32(_batch.Positions, i * 4, at);
            Marshal.WriteInt32(_batch.SequenceCounts, i * 4, 1);
            Marshal.WriteInt32(Marshal.ReadIntPtr(_batch.Sequences, i * nint.Size), sequence);
            Marshal.WriteByte(_batch.Wanted, i, last ? (byte)1 : (byte)0);
            if (last)
            {
                places.Add(i);
            }
        }

        var batch = _batch;
        batch.Count = tokens.Count;
        var failed = llama_decode(_context, batch);
        if (failed != 0)
        {
            _instruction = null;
            throw new InvalidOperationException($"The translation model failed ({failed}).");
        }

        return places;
    }

    /// <summary>Loads the libraries in the order they need each other.</summary>
    private static void Load(string libraryFolder)
    {
        lock (LoadLock)
        {
            if (_library != 0)
            {
                return;
            }

            var arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            var system = arm ? "linux-arm64" : "linux-x64";
            var folder = Path.Combine(libraryFolder, "runtimes", "translate", system);
            NativeLibrary.Load(Path.Combine(libraryFolder, "runtimes", system, "libgomp.so.1"));
            NativeLibrary.Load(Path.Combine(folder, "libggml-base.so"));
            NativeLibrary.Load(Path.Combine(folder, "libggml-cpu.so"));
            NativeLibrary.Load(Path.Combine(folder, "libggml.so"));
            var loaded = NativeLibrary.Load(Path.Combine(folder, "libllama.so"));
            NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(), (name, _, _) => name == Library ? loaded : 0);
            _library = loaded;
            llama_log_set(Quiet, 0);
            llama_backend_init();
        }
    }

#pragma warning disable SA1300, IDE1006 // the names of the library
    [DllImport(Library)]
    private static extern void llama_backend_init();

    [DllImport(Library)]
    private static extern void llama_log_set(LogCallback callback, nint data);

    [DllImport(Library)]
    private static extern ModelSettings llama_model_default_params();

    [DllImport(Library)]
    private static extern ContextSettings llama_context_default_params();

    [DllImport(Library)]
    private static extern nint llama_model_load_from_file([MarshalAs(UnmanagedType.LPUTF8Str)] string path, ModelSettings settings);

    [DllImport(Library)]
    private static extern nint llama_init_from_model(nint model, ContextSettings settings);

    [DllImport(Library)]
    private static extern void llama_model_free(nint model);

    [DllImport(Library)]
    private static extern void llama_free(nint context);

    [DllImport(Library)]
    private static extern nint llama_model_get_vocab(nint model);

    [DllImport(Library)]
    private static extern int llama_vocab_n_tokens(nint vocabulary);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool llama_vocab_is_eog(nint vocabulary, int token);

    [DllImport(Library)]
    private static extern int llama_tokenize(nint vocabulary, byte[] text, int length, [Out] int[] tokens, int most, [MarshalAs(UnmanagedType.I1)] bool addSpecial, [MarshalAs(UnmanagedType.I1)] bool parseSpecial);

    [DllImport(Library)]
    private static extern int llama_token_to_piece(nint vocabulary, int token, [Out] byte[] text, int length, int strip, [MarshalAs(UnmanagedType.I1)] bool special);

    [DllImport(Library)]
    private static extern nint llama_get_memory(nint context);

    [DllImport(Library)]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool llama_memory_seq_rm(nint memory, int sequence, int from, int to);

    [DllImport(Library)]
    private static extern Batch llama_batch_init(int tokens, int embeddings, int sequences);

    [DllImport(Library)]
    private static extern void llama_batch_free(Batch batch);

    [DllImport(Library)]
    private static extern int llama_decode(nint context, Batch batch);

    [DllImport(Library)]
    private static extern nint llama_get_logits_ith(nint context, int which);
#pragma warning restore SA1300, IDE1006

    [StructLayout(LayoutKind.Explicit, Size = 80)]
    private struct ModelSettings
    {
        [FieldOffset(16)]
        public int GpuLayers;
    }

    [StructLayout(LayoutKind.Explicit, Size = 176)]
    private struct ContextSettings
    {
        [FieldOffset(0)]
        public uint Length;

        [FieldOffset(4)]
        public uint Batch;

        [FieldOffset(12)]
        public uint Sequences;

        [FieldOffset(28)]
        public int Threads;

        [FieldOffset(32)]
        public int BatchThreads;

        [FieldOffset(168)]
        public nint Other;
    }

    /// <summary>Only passed on as it came.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct Batch
    {
        [FieldOffset(0)]
        public int Count;

        [FieldOffset(8)]
        public nint Tokens;

        [FieldOffset(16)]
        public nint Embeddings;

        [FieldOffset(24)]
        public nint Positions;

        [FieldOffset(32)]
        public nint SequenceCounts;

        [FieldOffset(40)]
        public nint Sequences;

        [FieldOffset(48)]
        public nint Wanted;
    }
}
