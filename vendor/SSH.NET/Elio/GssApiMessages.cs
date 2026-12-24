#nullable enable
using System;

namespace Renci.SshNet.Messages.Authentication
{
    /// <summary>Asks to log in with "gssapi-with-mic" (RFC 4462, section 3.2), offering one mechanism.</summary>
    internal sealed class RequestMessageGssApi : RequestMessage
    {
        public const string Name = "gssapi-with-mic";

        private readonly byte[] _mechanism;

        /// <param name="mechanism">The mechanism's object identifier in its DER encoding.</param>
        public RequestMessageGssApi(ServiceName serviceName, string username, byte[] mechanism)
            : base(serviceName, username, Name)
        {
            _mechanism = mechanism;
        }

        protected override int BufferCapacity
        {
            get { return base.BufferCapacity + 4 + 4 + _mechanism.Length; }
        }

        protected override void SaveData()
        {
            base.SaveData();
            Write((uint)1);
            WriteBinaryString(_mechanism);
        }
    }

    /// <summary>What the messages of such a login have in common: a number, one field of bytes, and one event of the session.</summary>
    internal abstract class GssApiMessage : Message
    {
        private readonly string _name;
        private readonly byte _number;

        protected GssApiMessage(string name, byte number, byte[] data)
        {
            _name = name;
            _number = number;
            Data = data;
        }

        public byte[] Data { get; protected set; }

        public override string MessageName
        {
            get { return _name; }
        }

        public override byte MessageNumber
        {
            get { return _number; }
        }

        protected override int BufferCapacity
        {
            get { return base.BufferCapacity + 4 + Data.Length; }
        }

        protected override void LoadData()
        {
            Data = ReadBinary();
        }

        protected override void SaveData()
        {
            WriteBinaryString(Data);
        }

        internal override void Process(Session session)
        {
            session.OnUserAuthenticationGssApiReceived(this);
        }
    }

    /// <summary>The server's choice of a mechanism: its object identifier in <see cref="GssApiMessage.Data"/>.</summary>
    internal sealed class GssApiResponseMessage : GssApiMessage
    {
        public GssApiResponseMessage()
            : base("SSH_MSG_USERAUTH_GSSAPI_RESPONSE", 60, Array.Empty<byte>())
        {
        }
    }

    /// <summary>A token of the exchange, from either side.</summary>
    internal sealed class GssApiTokenMessage : GssApiMessage
    {
        public GssApiTokenMessage()
            : this(Array.Empty<byte>())
        {
        }

        public GssApiTokenMessage(byte[] token)
            : base("SSH_MSG_USERAUTH_GSSAPI_TOKEN", 61, token)
        {
        }
    }

    /// <summary>
    /// The server's words for what went wrong. They are read past and never shown: OpenSSH says them to nobody who has not
    /// logged in, and a refusal follows them either way.
    /// </summary>
    internal sealed class GssApiErrorMessage : GssApiMessage
    {
        public GssApiErrorMessage()
            : base("SSH_MSG_USERAUTH_GSSAPI_ERROR", 64, Array.Empty<byte>())
        {
        }

        protected override void LoadData()
        {
            Data = ReadBytes();
        }
    }

    /// <summary>A last token of the server's with the reason it goes no further, which is read past as well.</summary>
    internal sealed class GssApiErrorTokenMessage : GssApiMessage
    {
        public GssApiErrorTokenMessage()
            : base("SSH_MSG_USERAUTH_GSSAPI_ERRTOK", 65, Array.Empty<byte>())
        {
        }
    }

    /// <summary>The signature that ends the exchange and ties it to this one connection.</summary>
    internal sealed class GssApiMicMessage : GssApiMessage
    {
        public GssApiMicMessage(byte[] signature)
            : base("SSH_MSG_USERAUTH_GSSAPI_MIC", 66, signature)
        {
        }
    }
}
