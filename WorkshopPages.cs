using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Steamworks;
using Terraria.Social.Base;
using Terraria.Social.Steam;

// Startup only. Launch up to three following detail pages while tML waits for
// the first. Use the original query flags and consume results in original order.
// Never cache Steam responses across requests or skip tML's validation.
public static class WorkshopPages
{
    private const int PageSize = (int)Constants.kNumUGCResultsPerPage;
    [ThreadStatic] private static Dictionary<int, Page> pages;
    [ThreadStatic] private static object owner;
    private delegate void Configure(ref UGCQueryHandle_t handle, QueryParameters query);
    private static readonly Configure ConfigureQuery = typeof(SteamedWraps)
        .GetMethod("ModifyQueryHandle", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Configure>();

    private sealed class Page : IDisposable
    {
        private readonly CallResult<SteamUGCQueryCompleted_t> callback;
        private readonly UGCQueryHandle_t handle;
        private readonly long started = Stopwatch.GetTimestamp();
        private SteamUGCQueryCompleted_t result;
        private volatile bool complete;
        private bool handedOff;

        internal Page(PublishedFileId_t[] ids, QueryParameters query)
        {
            handle = SteamUGC.CreateQueryUGCDetailsRequest(ids, (uint)ids.Length);
            callback = CallResult<SteamUGCQueryCompleted_t>.Create((value, failed) => {
                if (!failed) result = value;
                complete = true;
            });
            try {
                ConfigureQuery(ref handle, query);
                callback.Set(SteamUGC.SendQueryUGCRequest(handle));
            }
            catch { Dispose(); throw; }
        }

        internal bool Deliver(object receiver)
        {
            while (!complete && Stopwatch.GetElapsedTime(started).TotalSeconds < 10) {
                SteamedWraps.RunCallbacks();
                if (!complete) Thread.Sleep(1);
            }
            if (!complete || result.m_eResult != EResult.k_EResultOK || result.m_handle != handle) return false;
            var accept = receiver.GetType().GetMethod("OnWorkshopQueryInitialized", BindingFlags.NonPublic | BindingFlags.Instance)
                .CreateDelegate<Action<SteamUGCQueryCompleted_t, bool>>(receiver);
            accept(result, false);
            handedOff = true; // ReleaseWorkshopQuery owns this handle from here.
            return true;
        }

        public void Dispose()
        {
            callback.Dispose();
            if (!handedOff && handle != UGCQueryHandle_t.Invalid) SteamUGC.ReleaseQueryUGCRequest(handle);
        }
    }

    public static bool TryReceive(object receiver, QueryParameters query, int index)
    {
        if (!Startup.CheckingWorkshop || !SteamedWraps.SteamClient) return false;
        if (index == 0 && owner == null && query.searchModIds.Length > PageSize) {
            pages = new();
            owner = receiver;
            for (int page = 1; page < 4 && page * PageSize < query.searchModIds.Length; page++) {
                var ids = query.searchModIds.Skip(page * PageSize).Take(PageSize)
                    .Select(id => new PublishedFileId_t(ulong.Parse(id.m_ModPubId))).ToArray();
                pages.Add(page, new Page(ids, query));
            }
            FastLoad.Mark($"Workshop: overlapping {pages.Count} additional pages");
        }
        if (owner != receiver || !pages.Remove(index, out var pending)) return false;
        using (pending) return pending.Deliver(receiver);
    }

    internal static void End()
    {
        if (pages == null) return;
        foreach (var page in pages.Values) page.Dispose();
        pages = null;
        owner = null;
    }
}
