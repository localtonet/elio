using Renci.SshNet.Security;

namespace Elio.Tests;

/// <summary>
/// Keys and certificates made by OpenSSH's own ssh-keygen (OpenSSH 10.3p1), so that what Elio reads and checks is held
/// against what OpenSSH writes, and not only against the certificates these tests build themselves. Only public keys
/// and certificates are here: the private keys were made in a throwaway container and went with it.
/// </summary>
/// <remarks>
/// <code>
/// ssh-keygen -q -t ed25519 -N "" -C host -f host
/// ssh-keygen -q -t ed25519 -N "" -C ca-ed25519 -f ca_ed25519      (and: -t ecdsa -b 256, 384, 521; -t rsa -b 2048)
/// V=20260101000000Z:20360101000000Z
/// ssh-keygen -q -s ca_ed25519 -I vector-ed25519 -h -n "server.example.com,*.internal.example" -V $V -z 7 host.pub
/// ssh-keygen -q -s ca_rsa -t rsa-sha2-256 -I vector-rsa-256 -h -n server.example.com -V $V host.pub
/// ssh-keygen -q -s ca_rsa -t ssh-rsa -I vector-rsa-sha1 -h -n server.example.com -V $V host.pub
/// ssh-keygen -q -s ca_ed25519 -I vector-user -n server.example.com -V $V host.pub
/// ssh-keygen -q -s ca_ed25519 -I vector-noprincipals -h -V $V host.pub
/// ssh-keygen -q -s ca_ed25519 -I vector-forever -h -n server.example.com host.pub
/// ssh-keygen -q -s ca_ed25519 -I vector-critical -h -n server.example.com -V $V -O critical:example@elio.test=1 host.pub
/// ssh-keygen -q -s ca_ed25519 -I vector-extension -h -n server.example.com -V $V -O extension:example@elio.test=1 host.pub
/// </code>
/// The fingerprints are what <c>ssh-keygen -lf</c> printed for each public key.
/// </remarks>
internal static class OpenSshVectors
{
    /// <summary>The name the certificates are for. Those of the first kind are also for <c>*.internal.example</c>.</summary>
    public const string Host = "server.example.com";

    /// <summary>2026-01-01T00:00:00Z, from when the certificates with a validity period hold.</summary>
    public const long ValidAfter = 1767225600;

    /// <summary>2036-01-01T00:00:00Z, when they stop holding.</summary>
    public const long ValidBefore = 2082758400;

    /// <summary>The server's key, which every certificate here is about.</summary>
    public const string HostKey = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIKt8BUfZOeUeQIz+hFzDxPPSWKezrDUVqv4OWyjlsoQB";

    public const string HostKeyFingerprint = "SHA256:R+WnZ+MMFBw/eAX125U9JlnPH04L5HinOweI5fDcZcQ";

    public const string Ed25519Authority = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAILNJIQOw1B6VxGOBwq7lwFUH/62B0gusYc1rJVpurto7";

    public const string Ed25519AuthorityFingerprint = "SHA256:JS6npaI7xuJsDWMIxP2lBtKSsit1WWqTfkyn3/lD9wU";

    public const string P256Authority =
        "ecdsa-sha2-nistp256 AAAAE2VjZHNhLXNoYTItbmlzdHAyNTYAAAAIbmlzdHAyNTYAAABBBDxTRj3qgtiBYq5JdUKRqLV2zRUUIOUB4/chIWNve8FM" +
        "rAYpNeMRETtfXgUiLiGzUpALinhCfkg3/oqy/J9tvV8=";

    public const string P256AuthorityFingerprint = "SHA256:ZtmQsSGMbNIw8gtBQnzxP5O/sXdDEXKqNJjNHPya07M";

    public const string P384Authority =
        "ecdsa-sha2-nistp384 AAAAE2VjZHNhLXNoYTItbmlzdHAzODQAAAAIbmlzdHAzODQAAABhBEV96SG8I7NtaRw7DIPNVkCaNHcN8csorCivw/Yh3My+" +
        "6BZTI4gezhNVriLYRUsRi1pI4mu4zq63zlTmqGyiUe8XVVQSQU8d2kii11QmoANhMUc7cRxDtGUpriuEh37baA==";

    public const string P384AuthorityFingerprint = "SHA256:d5tPX8LnmYe3KpY4Tjnth7LfKs3ZbM4uYIJzGhQ5d0c";

    public const string P521Authority =
        "ecdsa-sha2-nistp521 AAAAE2VjZHNhLXNoYTItbmlzdHA1MjEAAAAIbmlzdHA1MjEAAACFBADQjxGLopUhFB1v52e7YqIPW02G4eLAIS3/2Le9R1/L" +
        "MCBoKqdhXb8SfwcuHNjFQ7sEN2PPqjgXa8BvDPpT4EQaMQH9npn8YZhfNmRFCjF9+VNSlIgdWH21YqEquCD782uyh6hrryeMXtBcSoRbAS4D5nS94lfL" +
        "PfNbVCC7QzYnBv+EzA==";

    public const string P521AuthorityFingerprint = "SHA256:UTm6iiMQdEawjVqRm5sMp2+L5DdIrMFoUQpgf7gtPQk";

    public const string RsaAuthority =
        "ssh-rsa AAAAB3NzaC1yc2EAAAADAQABAAABAQCoGjlnEE5A032s0vUVssQPrqarB+6cgW4YhJhWaJ5T6mdnZUA9f6C7igx/ySaNZtJ1HEMNDATSkGon" +
        "AtettEib3xrMieIL/4xi7miCR8kj70voi0+w0Hn/OMDEkuoKAuBrSzcyy/TcMh8ZbsiElrvq7Dq7HPq9tg+EW4hm0ppBkYCWuNbP10p/c54GP/Mz9pL3" +
        "iNkbWhW2hOk/3NfMWTqC43SngIS1wEJZpBAZkt630P4X7PvDhM34T4G7dvv8R0zN6bxGY0vcI/VvHqoFUzjqdxnGrz3duMQfFvrQu1/OuYt8GlHZS4e2" +
        "C5i4mDB9QYFs81enVTXMk30GnZ5NIW2N";

    public const string RsaAuthorityFingerprint = "SHA256:5DMJT4iqdMDvwB6ViXi4aOxld2aRhWOZbn6nB8pMA0M";

    /// <summary>A host certificate signed by the Ed25519 authority, serial 7.</summary>
    public const string CertificateByEd25519 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIGj5jkWTW6EjLTdqJsqqZ/WFSQ06PnrXbVHDMjqV+QGjAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAcAAAACAAAADnZlY3Rvci1lZDI1NTE5AAAALAAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAASKi5pbnRl" +
        "cm5hbC5leGFtcGxlAAAAAGlVuQAAAAAAfCRfAAAAAAAAAAAAAAAAAAAAADMAAAALc3NoLWVkMjU1MTkAAAAgs0khA7DUHpXEY4HCruXAVQf/rYHSC6xh" +
        "zWslWm6u2jsAAABTAAAAC3NzaC1lZDI1NTE5AAAAQLGWx6DM16R8M7J7ZdNc6WSwIx6U8IO0of41Z8NR1Nj/NR8s8kOoJy+Drr6AHxx7fBDC67sZah1P" +
        "nh+9L0LiVwQ=";

    /// <summary>The same, signed by the ECDSA authority on nistp256.</summary>
    public const string CertificateByP256 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIJGY/Ce/au49gGv8eVvQi+depL7fGhyFNxRxXJ13h3dIAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAcAAAACAAAAC3ZlY3Rvci1wMjU2AAAALAAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAASKi5pbnRlcm5h" +
        "bC5leGFtcGxlAAAAAGlVuQAAAAAAfCRfAAAAAAAAAAAAAAAAAAAAAGgAAAATZWNkc2Etc2hhMi1uaXN0cDI1NgAAAAhuaXN0cDI1NgAAAEEEPFNGPeqC" +
        "2IFirkl1QpGotXbNFRQg5QHj9yEhY297wUysBik14xERO19eBSIuIbNSkAuKeEJ+SDf+irL8n229XwAAAGQAAAATZWNkc2Etc2hhMi1uaXN0cDI1NgAA" +
        "AEkAAAAgcEeZuIQa02c9LLGqALIfIhJqFkKW0HlUy4S/9mstK84AAAAhAM3hshm6llGwUbrSo41IMWzsdcw82yDxVaaKzD+VMoYJ";

    /// <summary>The same, signed by the ECDSA authority on nistp384.</summary>
    public const string CertificateByP384 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAICFfFr5v1Mh1C88pAUx5CPFkoPBvgoL/2ZKNab0GeVhZAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAcAAAACAAAAC3ZlY3Rvci1wMzg0AAAALAAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAASKi5pbnRlcm5h" +
        "bC5leGFtcGxlAAAAAGlVuQAAAAAAfCRfAAAAAAAAAAAAAAAAAAAAAIgAAAATZWNkc2Etc2hhMi1uaXN0cDM4NAAAAAhuaXN0cDM4NAAAAGEERX3pIbwj" +
        "s21pHDsMg81WQJo0dw3xyyisKK/D9iHczL7oFlMjiB7OE1WuIthFSxGLWkjia7jOrrfOVOaobKJR7xdVVBJBTx3aSKLXVCagA2ExRztxHEO0ZSmuK4SH" +
        "fttoAAAAhAAAABNlY2RzYS1zaGEyLW5pc3RwMzg0AAAAaQAAADBLWJnLLVUFwyemYmGw4IGFlmBixbpUjJgbAGVisxrUGb9CqSanil1vtDylgPr5dmQA" +
        "AAAxAKurebNPIa4KTqA9lM62obJbMU+Ht5nNBiBNSIbGjzNk/fn6+2+NbqOJL7Ps+S/TAw==";

    /// <summary>The same, signed by the ECDSA authority on nistp521.</summary>
    public const string CertificateByP521 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAICUsxNN5LrFh8gkmCWwjojQMJ7aRnNSUpWvyiCthzNeUAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAcAAAACAAAAC3ZlY3Rvci1wNTIxAAAALAAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAASKi5pbnRlcm5h" +
        "bC5leGFtcGxlAAAAAGlVuQAAAAAAfCRfAAAAAAAAAAAAAAAAAAAAAKwAAAATZWNkc2Etc2hhMi1uaXN0cDUyMQAAAAhuaXN0cDUyMQAAAIUEANCPEYui" +
        "lSEUHW/nZ7tiog9bTYbh4sAhLf/Yt71HX8swIGgqp2FdvxJ/By4c2MVDuwQ3Y8+qOBdrwG8M+lPgRBoxAf2emfxhmF82ZEUKMX35U1KUiB1YfbVioSq4" +
        "IPvza7KHqGuvJ4xe0FxKhFsBLgPmdL3iV8s981tUILtDNicG/4TMAAAApgAAABNlY2RzYS1zaGEyLW5pc3RwNTIxAAAAiwAAAEF6jSW+yXbjm6DOInCu" +
        "MZQU/24dxUjn9knoOC6M/GPhCz2t0kn7+7233GoO+apmrTdhph1nSubuR++Gd+yEpddqSgAAAEIA3N7z9CnpuObCZa4HrS/oQrxJnUgWGl07Wu17xaxj" +
        "Z7uFGO7RxGESTO3Kvw6zVx02GLe1oPjKTbnR+Wd0hLoAS3A=";

    /// <summary>The same, signed by the RSA authority with rsa-sha2-512, which is what ssh-keygen does unless told otherwise.</summary>
    public const string CertificateByRsaSha512 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIBq+G903aEGtz6OSwJmQQk0BUQ5sGlTtJaHryEEOI74LAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAcAAAACAAAACnZlY3Rvci1yc2EAAAAsAAAAEnNlcnZlci5leGFtcGxlLmNvbQAAABIqLmludGVybmFs" +
        "LmV4YW1wbGUAAAAAaVW5AAAAAAB8JF8AAAAAAAAAAAAAAAAAAAABFwAAAAdzc2gtcnNhAAAAAwEAAQAAAQEAqBo5ZxBOQNN9rNL1FbLED66mqwfunIFu" +
        "GISYVmieU+pnZ2VAPX+gu4oMf8kmjWbSdRxDDQwE0pBqJwLXrbRIm98azIniC/+MYu5ogkfJI+9L6ItPsNB5/zjAxJLqCgLga0s3Msv03DIfGW7IhJa7" +
        "6uw6uxz6vbYPhFuIZtKaQZGAlrjWz9dKf3OeBj/zM/aS94jZG1oVtoTpP9zXzFk6guN0p4CEtcBCWaQQGZLet9D+F+z7w4TN+E+Bu3b7/EdMzem8RmNL" +
        "3CP1bx6qBVM46ncZxq893bjEHxb60LtfzrmLfBpR2UuHtguYuJgwfUGBbPNXp1U1zJN9Bp2eTSFtjQAAARQAAAAMcnNhLXNoYTItNTEyAAABACR3aJVE" +
        "Yy8bKx1p8SmIQoyJpGMgkaiB43kujm2sqn3p/4adoYJc1Hs0Cw2ul2ND6kL2vrPmIW67zgTDds5NfBUY+QxMqEx4WgngFToFkLe/JEtVVc35b8/0dPzn" +
        "z1cd/hubK4gFKLeB+rggYG4CWkxFhmpxvvNHRrR7nF7W+0b1DwTW2YznX3jQaJqdgRfng21UDEhlm4uKykUIebJUnvj1cUj7xWlm0/Dxq5qpMEBMFvQm" +
        "pHqxAwgUUiOP2wi4b/SK+2Zh6fG4IENf/qHNyVDAvpv5RQU3SfkN1ujgMew+GyU01KIweDErsRQko3tRKzETgJtp6bLX0LCT+DQnNW8=";

    /// <summary>Signed by the RSA authority with rsa-sha2-256.</summary>
    public const string CertificateByRsaSha256 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIFlCnl5WhYXgTWyba59qxYk1FL6ZHsgn1WKDuFADj0UbAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAADnZlY3Rvci1yc2EtMjU2AAAAFgAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAAAaVW5AAAA" +
        "AAB8JF8AAAAAAAAAAAAAAAAAAAABFwAAAAdzc2gtcnNhAAAAAwEAAQAAAQEAqBo5ZxBOQNN9rNL1FbLED66mqwfunIFuGISYVmieU+pnZ2VAPX+gu4oM" +
        "f8kmjWbSdRxDDQwE0pBqJwLXrbRIm98azIniC/+MYu5ogkfJI+9L6ItPsNB5/zjAxJLqCgLga0s3Msv03DIfGW7IhJa76uw6uxz6vbYPhFuIZtKaQZGA" +
        "lrjWz9dKf3OeBj/zM/aS94jZG1oVtoTpP9zXzFk6guN0p4CEtcBCWaQQGZLet9D+F+z7w4TN+E+Bu3b7/EdMzem8RmNL3CP1bx6qBVM46ncZxq893bjE" +
        "Hxb60LtfzrmLfBpR2UuHtguYuJgwfUGBbPNXp1U1zJN9Bp2eTSFtjQAAARQAAAAMcnNhLXNoYTItMjU2AAABAGz+xtZFWuyLqDuu6v8WQR+TijzM1ZGw" +
        "qlb6ajBBGngfvo1N4aCFW6C4r/9O0oIcNCe1TFBJx7gQkEBjXytwsD2FaONao/FGyKEOgwu/EZbttp0IpMg4XZrmZgUqx9Js79na+eSKWilWbrC7KKd1" +
        "dCp6AO9KBvfmC7uHBFE8dagOXM/LRd+pW74Y+GnuirJzPHjCdAszhNAfZTjDaSTYrcrlZUW2EccXoT3tfOdObkLgpRTXzO2gdGQNkKjPA2VksU1mGtzA" +
        "XqkTtqelvQhKZjfYSmDqciHQnmu9L/ruDvt0/jfwcemD2I5L7lRQmUHlHgK7H/ML9fV5uhaveA69ApE=";

    /// <summary>Signed by the RSA authority with ssh-rsa, which is RSA with SHA-1.</summary>
    public const string CertificateByRsaSha1 =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIEeRfwEtRucszBUafFUoaTDHTo4t+OHTzxJF14zi8UhAAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAAD3ZlY3Rvci1yc2Etc2hhMQAAABYAAAASc2VydmVyLmV4YW1wbGUuY29tAAAAAGlVuQAA" +
        "AAAAfCRfAAAAAAAAAAAAAAAAAAAAARcAAAAHc3NoLXJzYQAAAAMBAAEAAAEBAKgaOWcQTkDTfazS9RWyxA+upqsH7pyBbhiEmFZonlPqZ2dlQD1/oLuK" +
        "DH/JJo1m0nUcQw0MBNKQaicC1620SJvfGsyJ4gv/jGLuaIJHySPvS+iLT7DQef84wMSS6goC4GtLNzLL9NwyHxluyISWu+rsOrsc+r22D4RbiGbSmkGR" +
        "gJa41s/XSn9zngY/8zP2kveI2RtaFbaE6T/c18xZOoLjdKeAhLXAQlmkEBmS3rfQ/hfs+8OEzfhPgbt2+/xHTM3pvEZjS9wj9W8eqgVTOOp3GcavPd24" +
        "xB8W+tC7X865i3waUdlLh7YLmLiYMH1BgWzzV6dVNcyTfQadnk0hbY0AAAEPAAAAB3NzaC1yc2EAAAEAILlD70xB+1j3wAWYtH+LacwRxURFP3zbjdsc" +
        "PPtZhLawbplhqLvHSIpYmOKLIIgjpejjNPaO5avV5NO0dV1NNWuYUYrq57UD2DUs7k3fMLDg6EwgVZ2v7dHuTrboBkmyLwk10Ur90cnuNQfY3C8cgkq4" +
        "FW2jbfNCVO2X3mzS0xq5WcvGHlPTeR7osaT3VORuo2/3x7rirTZO0Hnuwqeda1c0Cc34kQPeHnHpyoQ8V2AYOL59iW4MgxMKDj03XwVJcwE+CCWsImyE" +
        "OGKQjZJgjWkNrxWCZHRyOHDcdqODl4Nk2U/s01BdOgtoRWymclrlMjz6AiVIDKXMaD+iSl3Urw==";

    /// <summary>A certificate for a user, signed by the Ed25519 authority, that names the host as its principal.</summary>
    public const string CertificateForAUser =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIME6MFtaJSd1iJB5GNZ8pUPID7p2AtuI6j02AIufcSFVAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAABAAAAC3ZlY3Rvci11c2VyAAAAFgAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAAAaVW5AAAAAAB8" +
        "JF8AAAAAAAAAAIIAAAAVcGVybWl0LVgxMS1mb3J3YXJkaW5nAAAAAAAAABdwZXJtaXQtYWdlbnQtZm9yd2FyZGluZwAAAAAAAAAWcGVybWl0LXBvcnQt" +
        "Zm9yd2FyZGluZwAAAAAAAAAKcGVybWl0LXB0eQAAAAAAAAAOcGVybWl0LXVzZXItcmMAAAAAAAAAAAAAADMAAAALc3NoLWVkMjU1MTkAAAAgs0khA7DU" +
        "HpXEY4HCruXAVQf/rYHSC6xhzWslWm6u2jsAAABTAAAAC3NzaC1lZDI1NTE5AAAAQMo9+cRWwQkkY3g6EYzd10qdaCx3cahUeRnZS9p1QC+lIkSef1E3" +
        "7Xn11SbENSqf2n89VihHSrWm0Afo0tTHwA4=";

    /// <summary>A host certificate that names no server at all.</summary>
    public const string CertificateWithoutPrincipals =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIG1/bKg5iIEYGCqsEvj++dgnrDPhOK5Y4tlyTqV8V+YTAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAAE3ZlY3Rvci1ub3ByaW5jaXBhbHMAAAAAAAAAAGlVuQAAAAAAfCRfAAAAAAAAAAAAAAAA" +
        "AAAAADMAAAALc3NoLWVkMjU1MTkAAAAgs0khA7DUHpXEY4HCruXAVQf/rYHSC6xhzWslWm6u2jsAAABTAAAAC3NzaC1lZDI1NTE5AAAAQEJ1YnaPQCSl" +
        "WcymXpxtzbPN3Hv+MGOlGlfFQU+u/rt1amXfo9kzJ84S1cDC6r6d0mqIiNBTzgckY5FIq4IzXA4=";

    /// <summary>A host certificate without a validity period: valid from 0 for ever.</summary>
    public const string CertificateForever =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIKGZhG+QMWASRu1AAYZOYDOWSf2FM+HOExau0qozEaFtAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAADnZlY3Rvci1mb3JldmVyAAAAFgAAABJzZXJ2ZXIuZXhhbXBsZS5jb20AAAAAAAAAAP//" +
        "////////AAAAAAAAAAAAAAAAAAAAMwAAAAtzc2gtZWQyNTUxOQAAACCzSSEDsNQelcRjgcKu5cBVB/+tgdILrGHNayVabq7aOwAAAFMAAAALc3NoLWVk" +
        "MjU1MTkAAABA3T58X7tA+tujNovp8xzvc6+1DltA/8/g4q+d6ANk0Qn8l5YhswsDYi+Gz87PfzNie5QoUZk0ztAOD4zbsSLwAA==";

    /// <summary>A host certificate with the critical option example@elio.test.</summary>
    public const string CertificateWithACriticalOption =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIMu2yhScRo9TQ2ahYLBVSGjgEvNjjFNnKGYCaLCB38xJAAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAAD3ZlY3Rvci1jcml0aWNhbAAAABYAAAASc2VydmVyLmV4YW1wbGUuY29tAAAAAGlVuQAA" +
        "AAAAfCRfAAAAAB4AAAARZXhhbXBsZUBlbGlvLnRlc3QAAAAFAAAAATEAAAAAAAAAAAAAADMAAAALc3NoLWVkMjU1MTkAAAAgs0khA7DUHpXEY4HCruXA" +
        "VQf/rYHSC6xhzWslWm6u2jsAAABTAAAAC3NzaC1lZDI1NTE5AAAAQNBl+ygcY4TW0qhev9rFQSVMj3SDdhvPD9gycxnNEC9q8tk4afmX6YlYAJT97ZJ5" +
        "emBhhr9AGK3sI8PtHwV8+gE=";

    /// <summary>A host certificate with the extension example@elio.test, which is not critical.</summary>
    public const string CertificateWithAnExtension =
        "AAAAIHNzaC1lZDI1NTE5LWNlcnQtdjAxQG9wZW5zc2guY29tAAAAIK9O/ZUwK4v19s2f5DZyia9s/L99NwOMBCjtApe71zT0AAAAIKt8BUfZOeUeQIz+" +
        "hFzDxPPSWKezrDUVqv4OWyjlsoQBAAAAAAAAAAAAAAACAAAAEHZlY3Rvci1leHRlbnNpb24AAAAWAAAAEnNlcnZlci5leGFtcGxlLmNvbQAAAABpVbkA" +
        "AAAAAHwkXwAAAAAAAAAAHgAAABFleGFtcGxlQGVsaW8udGVzdAAAAAUAAAABMQAAAAAAAAAzAAAAC3NzaC1lZDI1NTE5AAAAILNJIQOw1B6VxGOBwq7l" +
        "wFUH/62B0gusYc1rJVpurto7AAAAUwAAAAtzc2gtZWQyNTUxOQAAAEBDAmUHjXuYYCun9xV6ZxughRxN4mDH+onsY+mQyuhK9EQw7Q/vQEcCJ1PSDr8A" +
        "nv7iToIu2tZUFdcvWcGlOeEA";

    /// <summary>The bytes of a key or a certificate, from the base64 a .pub file holds after the type's name.</summary>
    public static byte[] Blob(string keyOrCertificate) => Convert.FromBase64String(keyOrCertificate.Split(' ')[^1]);

    /// <summary>A certificate as the SSH library reads it.</summary>
    public static Certificate Read(string certificate) => new(Blob(certificate));
}
