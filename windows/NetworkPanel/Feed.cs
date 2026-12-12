using System;
using System.IO;
using System.Threading.Tasks;

namespace MiniEapPanel
{
    // Owned by the tray OR by a standalone console, never by its attached viewer.
    sealed class Feed : IDisposable
    {
        readonly Mode mode;
        readonly string scenario;
        readonly Monitor monitor;
        readonly DailyUsage usage;
        internal readonly Journal JournalStore;
        Task<Sample> read;
        string entry;
        long next;
        bool refresh;

        internal Feed(Mode mode, string scenario, bool save)
        {
            this.mode = mode;
            this.scenario = scenario;
            monitor = new Monitor(mode == Mode.Local);
            if (mode != Mode.Demo)
                JournalStore = new Journal(save ? Journal.Folder : null, mode == Mode.Live && save);
            if (mode == Mode.Live && save)
                usage = new DailyUsage(Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData), "MiniEAP", "NetworkPanel"));
        }

        internal void Refresh() { refresh = true; }

        Sample Collect(bool force)
        {
            if (mode == Mode.Demo) return Program.Example(scenario);
            try
            {
                if (entry == null || force) entry = Connection.TaskAction(false);
                Sample s = monitor.Collect(force);
                s.Entry = entry;
                return s;
            }
            catch (Exception)
            {
                return new Sample { Authentication = Auth.Unavailable, Wake = Session.WakeTime() };
            }
        }

        internal static Sample Current(Sample sample, long wake)
        {
            if (sample.Wake == wake && (wake >= 0 || sample.Authentication != Auth.Accepted)) return sample;
            return new Sample { Authentication = Auth.Stale, Wake = wake };
        }

        internal Sample Poll()
        {
            long now = Session.GetTickCount64();
            Sample result = null;
            if (read != null && read.IsCompleted)
            {
                result = read.Result;
                read = null;
                if (mode != Mode.Demo) result = Current(result, Session.WakeTime());
                if (result.Now == 0 && result.Authentication == Auth.Stale) refresh = true;
                if (usage != null) usage.Apply(result);
                if (JournalStore != null) JournalStore.Observe(result, mode == Mode.Local);
            }
            if (read == null && (refresh || now >= next))
            {
                bool force = refresh;
                read = Task.Run(() => Collect(force));
                refresh = false;
                next = now + 1000;
            }
            return result;
        }

        public void Dispose()
        {
            if (usage != null) usage.Dispose();
            if (JournalStore != null) JournalStore.Dispose();
        }
    }
}
