package io.github.chenyyihao.boardingdock

import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.view.View
import android.widget.RemoteViews
import android.widget.RemoteViewsService

class FlightWidgetService : RemoteViewsService() {
    override fun onGetViewFactory(intent: Intent): RemoteViewsFactory {
        return FlightRowFactory(applicationContext)
    }
}

private class FlightRowFactory(private val context: Context) : RemoteViewsService.RemoteViewsFactory {
    private var items: List<FlightItem> = emptyList()

    override fun onCreate() {
        items = FlightRepository.loadCachedSnapshot(context).flights
    }

    override fun onDataSetChanged() {
        items = FlightRepository.loadCachedSnapshot(context).flights
    }

    override fun onDestroy() {
        items = emptyList()
    }

    override fun getCount(): Int = items.size

    override fun getViewAt(position: Int): RemoteViews {
        val rv = RemoteViews(context.packageName, R.layout.widget_flight_row)
        val item = items.getOrNull(position) ?: return rv

        // 复刻香港机场航蓝交错行底色
        val rowBg = if (position % 2 == 0) Color.parseColor("#0B1222") else Color.parseColor("#132B66")
        rv.setInt(R.id.row_root, "setBackgroundColor", rowBg)

        rv.setTextViewText(R.id.row_std, item.scheduledTime)
        rv.setTextViewText(R.id.row_flight, item.flightNumber)
        rv.setTextViewText(R.id.row_city, item.cityName)

        val bmp = FlightRepository.loadAirlineLogoBitmap(context, item.airlineCode)
        if (bmp != null) {
            rv.setViewVisibility(R.id.row_logo, View.VISIBLE)
            rv.setImageViewBitmap(R.id.row_logo, bmp)
        } else {
            rv.setViewVisibility(R.id.row_logo, View.GONE)
        }

        rv.setTextViewText(R.id.row_gate, item.gate)
        val gateTextColor = if (item.gate == "N/A" || item.gate == "--") {
            Color.parseColor("#6B5B18")
        } else {
            Color.parseColor("#0B1120")
        }
        rv.setTextColor(R.id.row_gate, gateTextColor)

        rv.setTextViewText(R.id.row_status, item.statusText)
        val (statusBgRes, statusTextColor) = when (item.statusKind) {
            FlightStatusKind.BOARDING -> R.drawable.bg_status_boarding to Color.parseColor("#052E16")
            FlightStatusKind.FINAL -> R.drawable.bg_status_alert to Color.parseColor("#FEF08A")
            FlightStatusKind.CANCEL -> R.drawable.bg_status_alert to Color.WHITE
            FlightStatusKind.DELAY, FlightStatusKind.CLOSED -> R.drawable.bg_status_delay to Color.WHITE
            FlightStatusKind.PREP, FlightStatusKind.INFO -> R.drawable.bg_status_info to Color.WHITE
            FlightStatusKind.NORMAL -> R.drawable.bg_status_badge to Color.parseColor("#E2E8F0")
        }
        rv.setInt(R.id.row_status, "setBackgroundResource", statusBgRes)
        rv.setTextColor(R.id.row_status, statusTextColor)

        val fillIn = Intent()
        rv.setOnClickFillInIntent(R.id.row_root, fillIn)
        return rv
    }

    override fun getLoadingView(): RemoteViews? = null
    override fun getViewTypeCount(): Int = 1
    override fun getItemId(position: Int): Long = position.toLong()
    override fun hasStableIds(): Boolean = false
}
