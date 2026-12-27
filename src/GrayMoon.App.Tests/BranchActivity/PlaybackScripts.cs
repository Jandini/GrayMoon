using GrayMoon.App.Tests.Conventions;

namespace GrayMoon.App.Tests.BranchActivity;

/// <summary>The modules of <see cref="ActivityScripts"/> with the camera and the playback, and helpers that play a story on a clock of the test.</summary>
internal static class PlaybackScripts
{
    public static ActivityScripts Create(int maxStatements = 0) =>
        new ActivityScripts(maxStatements).Run(Module("camera")).Run(Module("playback")).Run(Helpers);

    private static string Module(string name) =>
        File.ReadAllText(Path.Combine(ConventionSource.AppDirectory, "wwwroot", "js", "activity", $"activity-{name}.js"));

    private const string Helpers = """
        var C = window.grayMoonActivity.camera, P = window.grayMoonActivity.playback;

        // Commits 'a0', 'a1', ... of repository api, one for each entry: { at (seconds), files (a number or a list), group }.
        function gmStory(list, id, name) { return { id: id || 1, name: name || 'api', commits: list.map(function (c, i) {
            var files = Array.isArray(c.files) ? c.files : Array.from({ length: c.files === undefined ? 1 : c.files }, function (_, f) { return (i ? 'M' : 'A') + ' src/f' + f + '.cs'; });
            return { sha: c.sha || (name || 'a') + i, at: c.at === undefined ? i * 60 : c.at, files: files, subject: c.subject }; }) }; }
        function gmEven(count) { return Array.from({ length: count }, function () { return {}; }); }
        // The data; groups: the group of each step.
        function gmPieces(generation, repositories, groups, eventsInChunk) {
            var data = gmData(generation, repositories, eventsInChunk), at = 0;
            data.chunks.forEach(function (c) { c.steps.groupId = c.steps.groupId.map(function (g) { return groups ? groups[at++] : g; }); });
            return data;
        }
        function gmLoaded(repositories, groups) { return gmModel(gmPieces('g', repositories, groups)); }

        // Runs a playback with a frame every `frame` ms until it rests or `most` ms are over. log: [time, step] of every step.
        function gmPlay(p, from, frame, most) {
            var log = [], focus = [], t = from, settled = 0;
            for (; t <= from + most; t += frame) {
                var r = P.advance(p, t);
                r.steps.forEach(function (s) { log.push([t, s]); });
                if (r.focus) focus.push(r.focus);
                if (r.settled) settled++;
                if (!P.isRunning(p)) break;
            }
            return { log: log, steps: log.map(function (l) { return l[1]; }), focus: focus, settled: settled, end: t };
        }
        function gmRange(from, to) { var r = []; for (var i = from; i < to; i++) r.push(i); return r; }
        // What a command throws, or ''.
        function gmError(act) { try { act(); return ''; } catch (e) { return e.message; } }
        function gmState(p) { return p.state + ' ' + p.position; }
        """;
}
