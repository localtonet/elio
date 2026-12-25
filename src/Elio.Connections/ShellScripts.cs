using System.Globalization;
using System.Text;
using Elio.Core;

namespace Elio.Connections;

/// <summary>
/// One way of asking a server's <c>ls</c> for a long listing. They differ in how exactly the time is given, and each asks
/// for names to be printed as they are, where a program has to be asked for that.
/// </summary>
/// <param name="Id">The name the probe reports this form under.</param>
/// <param name="Flags">Letters added to <c>-lan</c>.</param>
/// <param name="Options">Long options, each with a space in front, or nothing.</param>
internal sealed record LsForm(string Id, string Flags, string Options)
{
    /// <summary>
    /// GNU coreutils, and the programs that take its options. The time to the nanosecond, and everything the
    /// environment could change about the output said out loud.
    /// </summary>
    public static readonly LsForm Gnu = new("gnu", string.Empty, " --full-time --quoting-style=literal --show-control-chars --block-size=1 --color=never");

    /// <summary>BusyBox and toybox: the time to the second or better.</summary>
    public static readonly LsForm FullTime = new("full", string.Empty, " --full-time");

    /// <summary>FreeBSD, macOS and the other BSDs: <c>-T</c> for the time to the second.</summary>
    public static readonly LsForm Bsd = new("bsd", "T", string.Empty);

    /// <summary>What POSIX promises and no more: the time to the minute, or to the day for an old file.</summary>
    public static readonly LsForm Posix = new("posix", string.Empty, string.Empty);

    /// <summary>Every form, the most exact first. The probe tries them all, and the first one that works is used.</summary>
    public static readonly IReadOnlyList<LsForm> All = [Gnu, FullTime, Bsd, Posix];
}

/// <summary>What a script says with its exit status, so that what went wrong is told in this app's words and language.</summary>
internal static class ShellExit
{
    public const int NotThere = 64;
    public const int NotAFolder = 65;
    public const int CannotEnter = 66;
    public const int NameTaken = 68;
    public const int NotAFile = 70;
    public const int NoTemporaryFile = 72;
    public const int FolderInTheWay = 74;
    public const int NotWritten = 75;
    public const int WrongSize = 76;
    public const int NotARegularFile = 77;
    public const int NotHandedOver = 78;
    public const int NotKnown = 79;
}

/// <summary>
/// The scripts a shell file source runs on a server. Each is a text fixed in this file: nothing a server sent and nothing
/// a user typed is ever part of a script. A path, a user name or a number reaches a script as an argument, <c>"$1"</c>
/// and so on, and is always used inside double quotes and after <c>--</c> where the program takes options.
/// </summary>
/// <remarks>
/// A script begins by taking its input from <c>/dev/null</c>, unless a file's content is what it is given on its input.
/// Under <c>sudo -S</c> the input is where the password was written, and if sudo did not need it, it would otherwise be
/// read by whatever the script runs. It then fixes the language, the time zone and where programs are looked for, since
/// all three change what the programs print, and says <see cref="Marker"/> on a line of its own: what a login shell's own
/// files print before that is thrown away, and without it the script is known not to have run at all.
/// </remarks>
internal static class ShellScripts
{
    /// <summary>
    /// The line every script prints first. sudo quotes the script in what it says when it refuses to run it, so the word
    /// alone proves nothing: it has to stand on a line by itself, which it never does in the script.
    /// </summary>
    public const string Marker = "elio-7c0f8a53-begin";

    // The usual folders come first, so that a program of the same name in a folder of the user's own is not the one that
    // runs. What is unset are the ways an account can change what ls prints without being asked on the command line.
    private const string Settings =
        "LC_ALL=C TZ=UTC0 PATH=/usr/bin:/bin:/usr/sbin:/sbin:$PATH\n" +
        "export LC_ALL TZ PATH\n" +
        "unset QUOTING_STYLE TIME_STYLE LS_BLOCK_SIZE BLOCK_SIZE CLICOLOR_FORCE\n";

    // The empty line ends whatever was printed before without a line break, such as a prompt.
    private const string Started = "echo; echo " + Marker + "\n";

    // For a script that reads nothing.
    private const string Quiet = "exec </dev/null\n" + Settings + Started;

    // For a script that is given a file's content on its input. Never run through sudo.
    private const string Fed = Settings + Started;

    // For the script sudo runs with a received file as its output. It says the marker on the other channel for that reason.
    private const string Handed = "exec </dev/null\n" + Settings + "echo >&2; echo " + Marker + " >&2\n";

    // Nothing is there, or a file, or a link to one. A link that leads nowhere is not followed: that would make a file
    // wherever the link says, and as root that can be anywhere.
    private const string OnlyAFile =
        "if [ -d \"$t\" ]; then exit 74; fi\n" +
        "if [ ! -f \"$t\" ] && { [ -e \"$t\" ] || [ -L \"$t\" ]; }; then exit 77; fi\n";

    // Before a file that is there is written over. Its old content is gone from that moment on, so nothing may stop the
    // new content half way: a program started from here ignores these signals as well.
    private const string Unstoppable = "trap '' HUP INT TERM PIPE\n";

    // For a script that has a file to remove at its end, whatever that end is. It says how to in a function named clean,
    // which begins by ignoring these signals: one that came in the middle would end the script, or the program that removes
    // the file, while the file is still there. A signal calls the function itself and does not leave that to the end of the
    // script, which may have begun already, and a shell does not begin it twice.
    private const string CleansUp =
        "trap clean EXIT\n" +
        "trap 'clean; exit 143' HUP INT TERM PIPE\n";

    public const string MakeFolder = Quiet +
        "if [ -e \"$1\" ] || [ -L \"$1\" ]; then exit 68; fi\n" +
        "mkdir -- \"$1\"\n";

    /// <summary>
    /// Makes a new folder named $1 that only this user can look into, and says where it is: with the other temporary files,
    /// or in the user's home where none of the folders for those can be written to.
    /// </summary>
    /// <remarks>
    /// Everybody can write to /tmp, so what is there already is never used, whoever made it: mkdir fails on any name that is
    /// taken, a link included, and makes the folder with its permissions in one step.
    /// </remarks>
    public const string MakePrivateFolder = Quiet +
        "umask 077\n" +
        "for d in /tmp \"$TMPDIR\" \"$HOME\"; do\n" +
        "  d=${d%/}\n" +
        "  case $d in /*) ;; *) continue ;; esac\n" +
        "  case $d in *//*|*/./*|*/../*|*/.|*/..) continue ;; esac\n" +
        "  if mkdir -- \"$d/$1\" 2>/dev/null; then printf '%s\\0' \"$d/$1\"; exit 0; fi\n" +
        "done\n" +
        "exit 72\n";

    /// <summary>
    /// Says which folder the terminal is in whose connection this runs on: that of the program in front there, or of the
    /// shell when the program's cannot be seen, as after sudo. Says nothing when that is the folder $1, by whatever name.
    /// </summary>
    /// <remarks>
    /// <para>
    /// sshd starts this beside the shell, so the two have a parent in common. What tells the shell from the other commands
    /// on the connection is that it has a terminal. Where two terminals share one connection there are two such shells,
    /// and which is meant cannot be known here. All of it is read from /proc, so only Linux can say it.
    /// </para>
    /// <para>
    /// In tmux what is in front is only a window onto shells that run elsewhere, and tmux is asked which one is shown.
    /// GNU screen has the same between them and nothing to ask, so nothing is said there instead of a wrong folder.
    /// </para>
    /// </remarks>
    public const string FolderOfTerminal = Quiet +
        "of() {\n" +
        "  s=; read -r s < \"/proc/$1/stat\" || return 1\n" +
        "  name=${s#*\"(\"}; name=${name%\")\"*}\n" + // a program may have brackets and spaces in its name
        "  set -- ${s##*\") \"}\n" +
        "  parent=$2 session=$4 tty=$5 front=$6\n" +
        "}\n" +
        "of $$ || exit 79\n" +
        "own=$session\n" +
        "of \"$own\" || exit 79\n" +
        "for p in \"$own\" \"$parent\"; do\n" + // Dropbear runs commands in its own session, OpenSSH each in a new one
        "  shell= kids= list=/proc/$p/task/$p/children\n" +
        "  if [ -r \"$list\" ]; then read -r kids < \"$list\"; else for f in /proc/[0-9]*; do kids=\"$kids ${f#/proc/}\"; done; fi\n" +
        "  for k in $kids; do\n" +
        "    of \"$k\" && [ \"$parent\" = \"$p\" ] && [ \"$tty\" != 0 ] && [ \"$session\" != \"$own\" ] || continue\n" +
        "    [ -z \"$shell\" ] || exit 79\n" +
        "    shell=$k shown=$front\n" +
        "  done\n" +
        "  [ -z \"$shell\" ] || break\n" +
        "done\n" +
        "[ -n \"$shell\" ] || exit 79\n" +
        "for p in \"$shown\" \"$shell\"; do\n" +
        "  of \"$p\" || continue\n" +
        "  case $name in\n" +
        "    screen*) exit 79 ;;\n" +
        "    tmux*)\n" +
        "      t=$(readlink \"/proc/$p/fd/0\") || exit 79\n" +
        "      d=$(tmux -u list-clients -F '#{client_tty} #{pane_current_path}' | while IFS= read -r l; do case $l in \"$t \"*) printf '%s' \"${l#\"$t \"}\"; break ;; esac; done)\n" +
        "      [ -d \"$d\" ] || exit 79 ;;\n" +
        "    *)\n" +
        "      d=$(readlink \"/proc/$p/cwd\" && echo .) || continue\n" + // so that a line break at the end of a name stays
        "      d=${d%??}\n" +
        "      [ -d \"$d\" ] || continue ;;\n" +
        "  esac\n" +
        "  if [ -z \"$1\" ] || ! [ \"$d\" -ef \"$1\" ]; then printf '%s\\0' \"$d\"; fi\n" +
        "  exit 0\n" +
        "done\n" +
        "exit 79\n";

    // set -C makes the shell refuse to write over a file, should one appear after the check.
    public const string MakeFile = Quiet +
        "if [ -e \"$1\" ] || [ -L \"$1\" ]; then exit 68; fi\n" +
        "set -C\n" +
        ": > \"$1\"\n";

    // $1 what to move, $2 where to. mv would put it inside a folder that is already there, and replace a file.
    public const string Move = Quiet +
        "if [ -e \"$2\" ] || [ -L \"$2\" ]; then exit 68; fi\n" +
        "mv -- \"$1\" \"$2\"\n";

    // A file or a link. rm does not follow a link, and without -r it leaves a folder alone.
    public const string DeleteFile = Quiet +
        "rm -f -- \"$1\"\n";

    // A folder with everything in it. rm does not follow the links it finds.
    public const string DeleteFolder = Quiet +
        "rm -rf -- \"$1\"\n";

    // $1 three octal digits, $2 the path. A folder keeps its set-user, set-group and sticky bits, which this app neither
    // shows nor sets and a plain number would take away: they are read from the first word ls prints and put in front.
    // chmod goes through a link, so it is the folder a link points at that is looked at.
    public const string ChangeMode = Quiet +
        "s=0\n" +
        "if [ -d \"$2\" ]; then\n" +
        "  m=$(ls -ldL -- \"$2\") || exit 1\n" +
        "  case $m in ???[sS]*) s=$((s+4)) ;; esac\n" +
        "  case $m in ??????[sS]*) s=$((s+2)) ;; esac\n" +
        "  case $m in ?????????[tT]*) s=$((s+1)) ;; esac\n" +
        "fi\n" +
        "chmod -- \"$s$1\" \"$2\"\n";

    /// <summary>
    /// Writes a file as the login user from what arrives on the input. $1 the file, $2 its folder, $3 how many bytes it
    /// must be, $4 the name of the temporary file, $5 the permissions a new file gets as three octal digits, or nothing
    /// where it gets the ones any new file has there.
    /// </summary>
    public const string Write = Fed + WriteFile;

    /// <summary>The same for a file of no bytes, which reads nothing: what marks the end of an empty input would become its content.</summary>
    public const string WriteEmpty = Quiet + WriteFile;

    // Everything is first kept in a new file and counted, and only then is the file itself touched: a transfer that was
    // cut short ends the input like a whole one does, and a file that cannot be read must not cost the one that is there.
    // set -C makes the shell open the new file itself, never one that is there already and never through a link.
    private const string WriteFile =
        "t=$1\n" +
        "d=$2\n" +
        "case $d in /) d= ;; esac\n" +
        "p=$d/$4\n" +
        OnlyAFile +

        // A file that is there is first opened without changing it, so that one that may not be written says so before
        // all of the content is sent. What is to go into it is kept for this user's eyes only, since the file may be
        // private. So is a new file that is to get permissions of its own, until it has them. One that is to have the
        // usual ones is kept with them from the start.
        "if [ -f \"$t\" ]; then\n" +
        "  : >> \"$t\" || exit 75\n" +
        "  umask 077\n" +

        // Beside the file, so that it is on the same disk; where the folder may not be written to, with the temporary files.
        "  [ -w \"$d/\" ] || p=${TMPDIR:-/tmp}/$4\n" +
        "fi\n" +
        "[ -z \"$5\" ] || umask 077\n" +
        "made=\n" +
        "clean() { trap '' HUP INT TERM PIPE; [ -z \"$made\" ] || rm -f -- \"$p\"; }\n" +
        CleansUp +
        "set -C\n" +

        // Noted before the file is made, since a signal can come in between, and taken back where it could not be made:
        // then whatever has that name is not this script's to remove.
        "made=1\n" +
        "{ cat || exit 75; } > \"$p\" || { made=; exit 75; }\n" +
        "s=$(wc -c < \"$p\") || exit 75\n" +
        "[ \"$((s))\" = \"$3\" ] || exit 76\n" +
        "if [ -f \"$t\" ]; then\n" +

        // Written into the file that is there, so that it keeps its owner, its permissions and the links to it.
        Unstoppable +
        "set +C\n" +
        "cat -- \"$p\" > \"$t\" || exit 75\n" +
        "else\n" +

        // Before it has its name, so that nobody finds the new file there with other permissions than these.
        "[ -z \"$5\" ] || chmod -- \"$5\" \"$p\" || exit 75\n" +
        "mv -f -- \"$p\" \"$t\" || exit 75\n" +
        "made=\n" +
        "fi\n" +
        "exit 0\n";

    /// <summary>
    /// Makes the temporary file an upload goes through where sudo has to put it in place, says its name, and waits. Run as
    /// the login user. When its input ends it removes the file, and its input ends when this app is done with the file, and
    /// also when the app or the connection is gone: so the file never outlives either.
    /// </summary>
    /// <remarks>
    /// The folder for temporary files is the account's own word. One that is not a plain whole path gives way to
    /// <c>/tmp</c>, so that the name that comes back is one this app will take. The one byte that is written into the file
    /// is not the upload's: <see cref="Install"/> knows by it that the file it was given is this one.
    /// </remarks>
    public const string Keep = Fed +
        "umask 077\n" +
        "d=${TMPDIR:-/tmp}\n" +
        "d=${d%/}\n" +
        "case $d in /*) ;; *) d=/tmp ;; esac\n" +
        "case $d in *//*|*/./*|*/../*|*/.|*/..) d=/tmp ;; esac\n" +
        "p=\n" +
        "clean() { trap '' HUP INT TERM PIPE; [ -z \"$p\" ] || rm -f -- \"$p\"; }\n" +
        CleansUp +
        "p=$(mktemp -- \"$d/elio-upload.XXXXXX\") || exit 72\n" +
        "printf x > \"$p\" || exit 75\n" +
        "printf '%s\\0' \"$p\"\n" +
        "cat > /dev/null\n" +
        "exit 0\n";

    /// <summary>
    /// Adds what arrives on the input to the file <see cref="Keep"/> made. $1 the file, $2 how many bytes it must then be,
    /// its first one included. Run as the login user. Unless all of it arrived, the file is of no use and is removed here
    /// as well, and so is one that this script made because the other had just been removed.
    /// </summary>
    public const string Fill = Fed +
        "umask 077\n" +
        "p=$1\n" +
        "clean() { trap '' HUP INT TERM PIPE; rm -f -- \"$p\"; }\n" +
        CleansUp +
        "[ -f \"$1\" ] || exit 72\n" +
        "cat >> \"$1\" || exit 75\n" +
        "s=$(wc -c < \"$1\") || exit 75\n" +
        "[ \"$((s))\" = \"$2\" ] || exit 76\n" +
        "trap - EXIT HUP INT TERM PIPE\n" +
        "exit 0\n";

    /// <summary>
    /// What sudo runs to put a received file in place. $1 the target, $2 the permissions a new file gets, as for
    /// <see cref="Write"/>. The received file is not named here: it is this script's output, opened for reading by the
    /// login user's shell. So the script works as any user, never opens a path in a folder everyone can write to, and what
    /// it copies cannot be exchanged for something else.
    /// </summary>
    public const string Install = Handed +
        "exec 3<&1 1>&2\n" +
        "t=$1\n" +
        OnlyAFile +

        // The byte Keep wrote. A sudo that records what commands print gives them a pipe of its own for their output, and
        // that is found out here, before the target is touched.
        "[ \"$(dd bs=1 count=1 <&3 2>/dev/null)\" = x ] || exit 78\n" +
        "if [ -f \"$t\" ]; then\n" +
        Unstoppable +
        "cat <&3 > \"$t\" || exit 75\n" +
        "exit 0\n" +
        "fi\n" +

        // A new file, which the shell makes itself and does not open through a link that appeared after the check. Where
        // it is to get permissions of its own, only its owner can read it until it has them. One that is not whole does
        // not stay, and neither does one that did not get its permissions.
        "[ -z \"$2\" ] || umask 077\n" +
        "made=\n" +
        "clean() { trap '' HUP INT TERM PIPE; [ -z \"$made\" ] || rm -f -- \"$t\"; }\n" +
        CleansUp +
        "set -C\n" +

        // Noted only once it is made: by now this can be the name of a file that somebody else has just put there.
        "{ made=1; cat <&3 || exit 75; } > \"$t\" || exit 75\n" +
        "[ -z \"$2\" ] || chmod -- \"$2\" \"$t\" || exit 75\n" +
        "made=\n" +
        "exit 0\n";

    /// <summary>
    /// What the login user's shell runs around <see cref="Install"/>. $1 the user, $2 that script, $3 the received file,
    /// $4 the target, $5 the permissions of a new file or nothing.
    /// </summary>
    public const string InstallWithPassword = CheckReceived + "LC_ALL=C sudo " + ShellCommandLine.AskingSudo + InstallAs;

    /// <summary>The same where sudo asks for no password, and must not wait for one.</summary>
    public const string InstallWithoutPassword = CheckReceived + "LC_ALL=C sudo " + ShellCommandLine.SilentSudo + InstallAs;

    // This one script does not begin by closing its input: the password for sudo is waiting there, and nothing but sudo
    // reads from it. A received file that is gone is said with the marker, so that it is not taken for sudo having refused.
    private const string CheckReceived =
        "if [ ! -f \"$3\" ] || [ ! -r \"$3\" ]; then echo >&2; echo " + Marker + " >&2; exit 72; fi\n";

    private const string InstallAs = " -u \"$1\" -- sh -c \"$2\" sh \"$4\" \"$5\" 1< \"$3\"\n";

    /// <summary>
    /// Finds out what the server is: who the commands run as, where that user starts, and which of the <see cref="LsForm"/>s
    /// its <c>ls</c> understands, by listing <c>/</c> each way. $1 comes back as it arrived, which shows whether the login
    /// shell reads quoted words the way <c>sh</c> does.
    /// </summary>
    public static string Probe()
    {
        var script = new StringBuilder(Quiet);
        script.Append("printf 'echo=%s\\0' \"$1\"\n");
        script.Append("printf 'user=%s\\0' \"$(id -un 2>/dev/null)\"\n");
        script.Append("printf 'home=%s\\0' \"$([ -n \"$HOME\" ] && cd -- \"$HOME\" 2>/dev/null && pwd)\"\n");
        script.Append("printf 'start=%s\\0' \"$(pwd 2>/dev/null)\"\n");
        foreach (LsForm form in LsForm.All)
            script.Append("printf '").Append(form.Id).Append("=%s\\0' \"$(ls -ldn").Append(form.Flags).Append(form.Options).Append(" -- / 2>/dev/null)\"\n");

        script.Append("exit 0\n");
        return script.ToString();
    }

    /// <summary>
    /// Lists the folder $1. What comes out, each part ended by a NUL: the long listing; what <c>ls</c> exited with; every
    /// name as the shell has it, with a letter in front; an empty part; and the listing once more with every link
    /// followed, if there is a link at all.
    /// </summary>
    /// <remarks>
    /// The names come from the shell because only the shell gives them exactly. A listing is lines, and a name can hold
    /// anything, a line break and a made-up line after it included, so a line is only ever used for the size, the time
    /// and the permissions of a name the shell gave. The letter is <c>d</c> for a folder, <c>l</c> for a link,
    /// <c>L</c> for a link to a folder and <c>f</c> for anything else. A name with a line break in it is not given at
    /// all: an <c>n</c> alone stands for it, and it is counted as not shown.
    /// </remarks>
    public static string List(LsForm form)
    {
        string options = form.Flags + form.Options;
        return Quiet +
            "[ -e \"$1\" ] || exit 64\n" +
            "[ -d \"$1\" ] || exit 65\n" +
            "cd -- \"$1\" || exit 66\n" +
            "ls -lan" + options + " -- .\n" +
            "printf '\\0%s\\0' \"$?\"\n" +
            "nl=$(printf '\\nx'); nl=${nl%x}\n" +
            "cr=$(printf '\\rx'); cr=${cr%x}\n" +
            "k=\n" +

            // A pattern that matches nothing stays as it is, and is then the name of nothing: every test below fails for it.
            "for f in .* *; do\n" +
            "  case $f in\n" +
            "    .|..) continue ;;\n" +
            "    *\"$nl\"*|*\"$cr\"*) printf 'n\\0'; continue ;;\n" +
            "  esac\n" +
            "  if [ -L \"./$f\" ]; then\n" +
            "    k=1\n" +
            "    if [ -d \"./$f\" ]; then printf 'L%s\\0' \"$f\"; else printf 'l%s\\0' \"$f\"; fi\n" +
            "  elif [ -d \"./$f\" ]; then printf 'd%s\\0' \"$f\"\n" +
            "  elif [ -e \"./$f\" ]; then printf 'f%s\\0' \"$f\"\n" +
            "  fi\n" +
            "done\n" +
            "printf '\\0'\n" +
            "if [ -n \"$k\" ]; then ls -lanL" + options + " -- . 2>/dev/null; fi\n" +
            "printf '\\0'\n" +
            "exit 0\n";
    }

    /// <summary>
    /// Looks at some names in the folder $1 one at a time: the ones no line of the listing could be told to belong to.
    /// The names are the arguments after the folder. For each there comes an <c>o</c>, the name and a NUL, the line of
    /// <c>ls</c> about it and a NUL; and for a link the same once more with an <c>l</c> and the line about what it points at.
    /// </summary>
    public static string ListSome(LsForm form)
    {
        string options = form.Flags + form.Options;
        return Quiet +
            "cd -- \"$1\" || exit 66\n" +
            "shift\n" +
            "for f in \"$@\"; do\n" +
            "  if [ -L \"./$f\" ] || [ -e \"./$f\" ]; then\n" +
            "    printf 'o%s\\0' \"$f\"; ls -ldn" + options + " -- \"./$f\" 2>/dev/null; printf '\\0'\n" +
            "    if [ -L \"./$f\" ]; then printf 'l%s\\0' \"$f\"; ls -ldnL" + options + " -- \"./$f\" 2>/dev/null; printf '\\0'; fi\n" +
            "  fi\n" +
            "done\n" +
            "exit 0\n";
    }

    /// <summary>One line about $1, following a link to what it points at.</summary>
    public static string Stat(LsForm form) =>
        Quiet +
        "[ -e \"$1\" ] || exit 64\n" +
        "ls -ldnL" + form.Flags + form.Options + " -- \"$1\"\n";

    /// <summary>
    /// Sends a part of the file $1. $2 is the size of a block, $3 how many blocks to pass over and $4 how many to send. First
    /// come two lines about the file, each ended by a NUL: the one from before it was opened and the one from after. They
    /// begin with its inode number, which says whether the file that was opened is the one the lines are about, and whether
    /// it is the one an earlier part came from: another one may have taken its name.
    /// </summary>
    /// <remarks>
    /// Only a file is opened: a device would never end, and a pipe would wait for someone to write to it. One that is said to
    /// be empty is sent whole. That is how the files in /proc look, which the system makes up anew each time they are opened.
    /// </remarks>
    public static string Read(LsForm form)
    {
        string look = "ls -ildnL" + form.Flags + form.Options + " -- \"$1\"; printf '\\0'\n";
        return Quiet +
            "[ -e \"$1\" ] || exit 64\n" +
            "[ -f \"$1\" ] || exit 70\n" +
            look +
            "exec 3< \"$1\" || exit 1\n" +
            look +
            "if [ \"$3\" = 0 ] && [ ! -s \"$1\" ]; then cat <&3; else dd bs=\"$2\" skip=\"$3\" count=\"$4\" <&3; fi\n";
    }

    /// <summary>
    /// A command line built elsewhere in this app, by <see cref="Archives"/>, <see cref="ContentSearchCommand"/>,
    /// <see cref="PermissionCommand"/> or <see cref="CopyCommand"/>, run after the same beginning as every script. It is
    /// the one text here that is not fixed in this file, and those builders quote every name they put in it.
    /// </summary>
    public static string Around(string commandLine) => Quiet + commandLine + "\n";
}

/// <summary>
/// The one place where a command line for a shell file source is put together. A command line is always the same few
/// fixed words, one of the <see cref="ShellScripts"/> in single quotes, and its arguments, each in single quotes.
/// </summary>
internal static class ShellCommandLine
{
    /// <summary>
    /// How sudo is asked where it wants a password: it reads one line from its input and prints no prompt. <c>-k</c> with
    /// a command makes it pay no regard to a password it remembers from before. So it always reads the line that is
    /// written for it, which would otherwise be left for whatever it runs, and what is done here leaves nothing
    /// remembered that something else could use.
    /// </summary>
    public const string AskingSudo = "-k -S -p ''";

    /// <summary>How sudo is asked where it wants no password, or to find that out: it fails at once instead of asking.</summary>
    public const string SilentSudo = "-n";

    /// <summary>A script run as the user who logged in.</summary>
    public static string Plain(string script, params string[] arguments) =>
        "LC_ALL=C sh -c " + PosixQuote.Single(script) + " sh" + Quoted(arguments);

    /// <summary>A script run as another user. The password, where sudo wants one, is not in here: it goes to sudo's input.</summary>
    /// <exception cref="ArgumentException">The user name is not one that may be used.</exception>
    public static string Sudo(string user, bool withPassword, string script, params string[] arguments) =>
        "LC_ALL=C sudo " + (withPassword ? AskingSudo : SilentSudo) + " -u " + PosixQuote.Single(ShellSudo.Checked(user)) + " -- sh -c " + PosixQuote.Single(script) + " sh" + Quoted(arguments);

    /// <summary>Puts a received file in place as another user.</summary>
    /// <param name="mode">The permissions of a new file, from <see cref="ModeDigits"/>, or nothing.</param>
    /// <exception cref="ArgumentException">The user name is not one that may be used.</exception>
    public static string Install(string user, bool withPassword, string received, string target, string mode) =>
        Plain(withPassword ? ShellScripts.InstallWithPassword : ShellScripts.InstallWithoutPassword, ShellSudo.Checked(user), ShellScripts.Install, received, target, mode);

    /// <summary>A number as a script expects it: digits and nothing else, whatever the language of this computer.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Nine permission bits as the three octal digits <c>chmod</c> takes, and nothing where there are none to set.
    /// Anything above the nine is left out.
    /// </summary>
    public static string ModeDigits(int? mode) => mode is int bits ? $"{(bits >> 6) & 7}{(bits >> 3) & 7}{bits & 7}" : string.Empty;

    /// <summary>How much longer a command line gets with this argument in it.</summary>
    public static int QuotedBytes(string argument) => Encoding.UTF8.GetByteCount(PosixQuote.Single(argument)) + 1;

    private static string Quoted(string[] arguments)
    {
        var text = new StringBuilder();
        foreach (string argument in arguments) text.Append(' ').Append(PosixQuote.Single(argument));
        return text.ToString();
    }
}

/// <summary>What a path has to be before a command is run on it, possibly as root.</summary>
internal static class ShellPath
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// The path itself, if it is a complete one with nothing in it that a command could take another way: it starts at
    /// the root, has no <c>.</c> or <c>..</c> and no empty part, does not end with a slash, and holds no NUL and no line break.
    /// </summary>
    /// <remarks>
    /// The quoting already keeps any path one word. This is about what the word means to the program that gets it:
    /// <c>rm -rf</c> on a path that ends with a slash goes into what a link points at, <c>..</c> leads out of the folder
    /// that was shown, and a path that does not start at the root depends on where the command happens to run. Half of a
    /// character that takes two would be sent as another character, and so name another file.
    /// </remarks>
    /// <exception cref="IOException">The path is not such a one.</exception>
    public static string Checked(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Contains('\0')) throw new IOException(L.T("A name cannot hold a null character."));
        if (path.Contains('\n') || path.Contains('\r')) throw new IOException(L.T("A name with a line break in it cannot be used here."));
        if (!path.StartsWith('/')) throw new IOException(L.T("Type the whole path, starting with /."));

        try
        {
            _ = Strict.GetByteCount(path);
        }
        catch (ArgumentException)
        {
            throw new IOException(L.T("This name cannot be sent to the server as it is."));
        }

        if (path == "/") return path;

        foreach (string part in path[1..].Split('/'))
        {
            if (part is "" or "." or "..") throw new IOException(L.T("Type the whole path, starting with /."));
        }

        return path;
    }

    /// <summary>The same, for something that is about to be changed or removed: the root itself is never that.</summary>
    /// <exception cref="IOException">The path is the root, or not a path that may be used.</exception>
    public static string CheckedBelowRoot(string path) =>
        Checked(path) == "/" ? throw new IOException(L.T("This cannot be done to the top folder.")) : path;
}
