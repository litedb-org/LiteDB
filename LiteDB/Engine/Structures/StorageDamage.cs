using System;
using System.IO;

namespace LiteDB.Engine
{
    /// <summary>
    /// Reports damaged stored bytes as <see cref="LiteException.INVALID_DATAFILE_STATE"/>, the only error that marks
    /// the file for AutoRebuild. Use it only around decoders of bytes that are already in memory: page reads run
    /// code of the caller's stream, whose failures are not damage and must keep their type.
    /// </summary>
    internal static class StorageDamage
    {
        /// <summary>
        /// What a decoder throws for bytes no writer produces. Disposal, memory and I/O failures are not in the list.
        /// </summary>
        internal static bool IsDecodeFailure(Exception ex) =>
            ex is ArgumentException || // includes DecoderFallbackException and ArgumentOutOfRangeException
            ex is IndexOutOfRangeException ||
            ex is OverflowException ||
            ex is FormatException ||
            ex is InvalidCastException ||
            ex is InvalidDataException ||
            ex is NotSupportedException ||
            ex is NotImplementedException;

        /// <summary>
        /// What an index expression throws for values that no indexed document had.
        /// </summary>
        internal static bool IsEvaluationFailure(Exception ex) =>
            IsDecodeFailure(ex) || ex is ArithmeticException || ex is NullReferenceException;

        /// <summary>
        /// Whether a rebuild can pass a structure that failed with this error. Every other failure must stop it: a
        /// database without the documents that could not be read just now would replace the file. A thread with too little
        /// stack for a deeply nested document says nothing about the file either.
        /// </summary>
        internal static bool IsDamage(Exception ex) => (ex is LiteException lite && !lite.StackExhausted) || IsDecodeFailure(ex) ||
            (ex is InvalidOperationException && !(ex is ObjectDisposedException) &&
                !(ex.InnerException is LiteException { StackExhausted: true })); // a sort wraps the errors of its comparer

        internal static LiteException Report(Exception cause, string structure) =>
            new LiteException(LiteException.INVALID_DATAFILE_STATE, cause, "{0} is damaged: {1}", structure, cause.Message);
    }
}
