package org.dudi.direct.check

import android.app.Activity
import android.graphics.Color
import android.os.Bundle
import android.view.WindowInsets
import android.webkit.WebView
import android.webkit.WebViewClient

/**
 * Shows a design mock full screen, edge to edge under the real status and gesture bars, so it can be judged at the
 * phone's true size:  adb shell am start -n org.dudi.direct.check/.MockActivity -e url http://10.0.2.2:8765/phone/01-home.html
 * The page gets the bar heights and the phone's font scale as ?top=&bottom=&fs= (phone.js reads them).
 */
class MockActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val url = intent.getStringExtra("url") ?: return finish()
        val web = WebView(this).apply {
            setBackgroundColor(Color.parseColor("#0B0E14"))
            settings.javaScriptEnabled = true
            settings.textZoom = 100   // the page applies the font scale itself (--fs)
            settings.loadWithOverviewMode = false
            settings.useWideViewPort = true
            webViewClient = WebViewClient()
        }
        setContentView(web)
        web.setOnApplyWindowInsetsListener { view, insets ->
            val bars = insets.getInsets(WindowInsets.Type.systemBars())
            val density = resources.displayMetrics.density
            val fontScale = resources.configuration.fontScale
            val sep = if (url.contains('?')) '&' else '?'
            val full = "$url${sep}top=${(bars.top / density).toInt()}&bottom=${(bars.bottom / density).toInt()}&fs=$fontScale"
            if (view.tag != full) {
                view.tag = full
                web.loadUrl(full)
            }
            insets
        }
    }
}
