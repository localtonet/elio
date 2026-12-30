using System.Net;
using Elio.Core;

namespace Elio.Remote;

/// <summary>The one page a browser gets before it has logged in. Plain and small, so that there is little of it to keep right.</summary>
internal static class LoginPage
{
    // Served to anyone, since the page that asks for the password shows them too.
    public static byte[] Icon { get; } = Embedded("icon.svg");

    public static byte[] Favicon { get; } = Embedded("favicon.ico");

    private static byte[] Embedded(string name)
    {
        using Stream stream = typeof(LoginPage).Assembly.GetManifestResourceStream(name)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static string Html(bool hasPassword)
    {
        static string Say(string text) => WebUtility.HtmlEncode(text);

        string code = $"""<label>{Say(L.T("Setup code"))}<input id="code" autocomplete="one-time-code" autocapitalize="characters" spellcheck="false"></label>""";
        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Elio</title>
            <link rel="icon" href="favicon.ico" sizes="32x32">
            <link rel="icon" href="icon.svg" type="image/svg+xml">
            <style>
            body{margin:0;min-height:100vh;display:grid;place-items:center;background:#0f1216;color:#e8e6e3;font:15px system-ui,sans-serif}
            form{width:min(20rem,88vw);display:grid;gap:.75rem}
            h1{font-size:1.6rem;margin:0 0 .5rem;text-align:center}
            form>img{justify-self:center}
            label{display:grid;gap:.3rem;color:#9aa3ae}
            input{font:inherit;padding:.6rem .7rem;border:1px solid #2b323b;border-radius:8px;background:#171b21;color:#e8e6e3}
            button{font:inherit;padding:.65rem;border:0;border-radius:8px;background:#ffb020;color:#14161a;cursor:pointer}
            p{margin:0;color:#ff8a7a;min-height:1.2em}
            a{color:#9aa3ae}
            </style>
            </head>
            <body>
            <form id="form" data-setup="{{(hasPassword ? "no" : "yes")}}">
            <img src="icon.svg" width="80" height="80" alt="">
            <h1>Elio</h1>
            {{(hasPassword ? string.Empty : code)}}
            <label>{{Say(hasPassword ? L.T("Password") : L.T("Choose a password"))}}<input id="password" type="password" autocomplete="{{(hasPassword ? "current-password" : "new-password")}}"></label>
            <button>{{Say(hasPassword ? L.T("Log in") : L.T("Set password and log in"))}}</button>
            <p id="said" role="alert"></p>
            </form>
            <script src="login.js"></script>
            </body>
            </html>
            """;
    }

    public const string Script = """
        const form = document.getElementById('form'), said = document.getElementById('said');
        form.addEventListener('submit', async event => {
          event.preventDefault();
          said.textContent = '';
          const setup = form.dataset.setup === 'yes';
          const body = { password: document.getElementById('password').value };
          if (setup) body.code = document.getElementById('code').value;
          const answer = await fetch(setup ? 'api/setup' : 'api/login', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
          if (answer.ok) location.replace('./');
          else said.textContent = await answer.text();
        });
        """;
}
