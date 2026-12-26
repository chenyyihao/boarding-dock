package io.github.chenyyihao.boardingdock

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.net.Uri
import android.widget.RemoteViews
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/**
 * 原生安卓桌面小组件控制器（AppWidgetProvider）：
 * - 支持多实例、自由拉伸缩放、桌面直接上下滚动浏览航班
 * - 顶部支持一键「切换出/进港」「立即刷新」「打开大屏/设置」
 */
class FlightWidgetProvider : AppWidgetProvider() {

    override fun onUpdate(
        context: Context,
        appWidgetManager: AppWidgetManager,
        appWidgetIds: IntArray
    ) {
        FlightRefreshWorker.schedulePeriodic(context)
        for (widgetId in appWidgetIds) {
            renderWidget(context, appWidgetManager, widgetId, isRefreshing = false)
        }
        FlightRefreshWorker.enqueueImmediate(context)
    }

    override fun onEnabled(context: Context) {
        super.onEnabled(context)
        FlightRefreshWorker.schedulePeriodic(context)
        FlightRefreshWorker.enqueueImmediate(context)
    }

    override fun onReceive(context: Context, intent: Intent) {
        super.onReceive(context, intent)
        when (intent.action) {
            ACTION_REFRESH -> {
                triggerInstantRefresh(context)
            }
            ACTION_TOGGLE_VIEW -> {
                val settings = AppSettings(context)
                settings.defaultView = if (settings.defaultView == "dep") "arr" else "dep"
                triggerInstantRefresh(context)
            }
        }
    }

    private fun triggerInstantRefresh(context: Context) {
        val pending = goAsync()
        val appCtx = context.applicationContext
        val mgr = AppWidgetManager.getInstance(appCtx)
        val ids = mgr.getAppWidgetIds(ComponentName(appCtx, FlightWidgetProvider::class.java))
        for (id in ids) {
            renderWidget(appCtx, mgr, id, isRefreshing = true)
        }

        CoroutineScope(Dispatchers.IO).launch {
            try {
                FlightRepository.fetchAndCache(appCtx)
                updateAllWidgets(appCtx)
            } finally {
                pending.finish()
            }
        }
    }

    companion object {
        const val ACTION_REFRESH = "io.github.chenyyihao.boardingdock.ACTION_WIDGET_REFRESH"
        const val ACTION_TOGGLE_VIEW = "io.github.chenyyihao.boardingdock.ACTION_WIDGET_TOGGLE_VIEW"

        fun updateAllWidgets(context: Context) {
            val appCtx = context.applicationContext
            val mgr = AppWidgetManager.getInstance(appCtx)
            val ids = mgr.getAppWidgetIds(ComponentName(appCtx, FlightWidgetProvider::class.java))
            if (ids.isEmpty()) return
            for (id in ids) {
                renderWidget(appCtx, mgr, id, isRefreshing = false)
            }
            mgr.notifyAppWidgetViewDataChanged(ids, R.id.widget_list)
        }

        fun renderWidget(
            context: Context,
            appWidgetManager: AppWidgetManager,
            appWidgetId: Int,
            isRefreshing: Boolean
        ) {
            val settings = AppSettings(context)
            val snap = FlightRepository.loadCachedSnapshot(context)
            val isArr = settings.defaultView == "arr"
            val airportCode = settings.airportCode
            val airportName = FlightRepository.airportLabel(airportCode)

            val views = RemoteViews(context.packageName, R.layout.widget_fids)

            val viewLabel = if (isArr) "进港" else "出港"
            views.setTextViewText(R.id.widget_title, "✈ $airportCode $airportName·$viewLabel")
            views.setTextViewText(R.id.widget_btn_view, if (isArr) "切出港" else "切进港")
            views.setTextViewText(R.id.widget_col_city, if (isArr) "航司 / 出发地" else "航司 / 目的地")
            views.setTextViewText(R.id.widget_col_gate, if (isArr) "转盘" else "登机口")

            val updatedLabel = if (isRefreshing) "刷新中…" else snap.updatedAt
            views.setTextViewText(R.id.widget_updated, updatedLabel)

            val emptyText = when {
                isRefreshing -> "正在拉取实时航班…"
                snap.notice.isNotBlank() -> snap.notice
                else -> "暂无航班数据\n点击右上角 ↻ 刷新或 ⚙ 设置机场"
            }
            views.setTextViewText(R.id.widget_empty, emptyText)

            // 绑定桌面原生可滚动 ListView
            val svcIntent = Intent(context, FlightWidgetService::class.java).apply {
                putExtra(AppWidgetManager.EXTRA_APPWIDGET_ID, appWidgetId)
                data = Uri.parse(toUri(Intent.URI_INTENT_SCHEME))
            }
            views.setRemoteAdapter(R.id.widget_list, svcIntent)
            views.setEmptyView(R.id.widget_list, R.id.widget_empty)

            // 刷新按钮
            val refreshIntent = Intent(context, FlightWidgetProvider::class.java).apply {
                action = ACTION_REFRESH
            }
            val refreshPi = PendingIntent.getBroadcast(
                context,
                1001,
                refreshIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_btn_refresh, refreshPi)

            // 出/进港切换按钮
            val toggleIntent = Intent(context, FlightWidgetProvider::class.java).apply {
                action = ACTION_TOGGLE_VIEW
            }
            val togglePi = PendingIntent.getBroadcast(
                context,
                1002,
                toggleIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_btn_view, togglePi)

            // 打开主 App 大屏 / 设置
            val openIntent = Intent(context, MainActivity::class.java).apply {
                flags = Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_CLEAR_TOP
            }
            val openPi = PendingIntent.getActivity(
                context,
                1003,
                openIntent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_btn_open, openPi)
            views.setOnClickPendingIntent(R.id.widget_title, openPi)
            views.setPendingIntentTemplate(R.id.widget_list, openPi)

            appWidgetManager.updateAppWidget(appWidgetId, views)
        }
    }
}
