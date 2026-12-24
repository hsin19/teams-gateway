namespace TeamsGateway.Gateway.Flows;

public static class FlowsExtensions
{
    /// <summary>把訂閱中對話的訊息同步進 DB：Trouter 即時推播是主路徑，回補 / 輪詢 / 慢更新補它漏的。</summary>
    public static void AddGatewayFlows(this IHostApplicationBuilder builder)
    {
        // 自訂 metrics（推播可靠度），跟 ServiceDefaults 的 OpenTelemetry 一起匯出
        builder.Services.AddSingleton<GatewayMetrics>();
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter(GatewayMetrics.MeterName));

        // 收訊息 → 寫進內部事件 log（PublishedEvents）→ bus 通知「有新的」→ SSE / 各 sink 從自己的游標讀（ADR 0006）
        builder.Services.AddSingleton<MessageIngestor>();
        builder.Services.AddHostedService<TrouterBackgroundService>();

        // 只追訂閱中的對話，並在訂閱 / 啟動時回補歷史（搜尋只找得到存下來的，ADR 0016）
        builder.Services.AddScoped<Backfiller>();
        builder.Services.AddHostedService<StartupBackfillService>();
        builder.Services.AddHostedService<ReconcileService>(); // 慢更新：定期補編輯 / 刪除
        builder.Services.AddHostedService<PollService>();      // 輪詢保險：補 Trouter 漏推的新訊息
        builder.Services.AddHostedService<SearchTextBackfillService>(); // 補舊訊息的搜尋文字，補完就結束
    }
}
