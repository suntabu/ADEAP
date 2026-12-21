using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

namespace AdeapEditor.Core;

/// <summary>A stable diagnostic contract; presentation and localized text belong to the client.</summary>
internal sealed class AdeapDocumentException : IOException
{
    internal string ErrorCode { get; }
    internal IReadOnlyDictionary<string, string> Arguments { get; }

    internal AdeapDocumentException(string errorCode, IReadOnlyDictionary<string, string>? arguments = null,
        Exception? innerException = null) : base(errorCode, innerException)
    {
        ErrorCode = errorCode;
        Arguments = new ReadOnlyDictionary<string, string>(arguments is null
            ? new Dictionary<string, string>() : new Dictionary<string, string>(arguments));
    }
}
