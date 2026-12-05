package org.selfhosted.devcon.client

import android.Manifest
import android.annotation.SuppressLint
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Bundle
import android.util.Log
import android.view.ViewGroup
import android.webkit.JavascriptInterface
import android.webkit.ValueCallback
import android.webkit.WebChromeClient
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import androidx.activity.OnBackPressedCallback
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.webkit.WebViewAssetLoader
import androidx.webkit.WebViewCompat
import androidx.webkit.WebViewFeature
import org.selfhosted.devcon.BuildConfig
import org.selfhosted.devcon.DevConApp
import org.selfhosted.devcon.host.Auth
import org.selfhosted.devcon.host.HostService
import org.selfhosted.devcon.setup.SetupActivity

/** Client shell: hosts the shared web UI (assets/ui) in a WebView, with the native bridge and local proxy. */
class MainActivity : AppCompatActivity() {
    companion object {
        const val START_URL = "https://appassets.androidplatform.net/assets/ui/index.html"
        private const val TAG = "DevCon/Main"
    }

    private lateinit var web: WebView
    private var fileCallback: ValueCallback<Array<Uri>>? = null

    private val pickFiles = registerForActivityResult(ActivityResultContracts.OpenMultipleDocuments()) { uris ->
        fileCallback?.onReceiveValue(uris.toTypedArray())
        fileCallback = null
    }

    private val askNotifications = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    @SuppressLint("SetJavaScriptEnabled")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        LocalProxy.start()
        Bridge.attach(this)

        if (checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            askNotifications.launch(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (DevConApp.prefs.sharing && Auth.passwordSet()) HostService.start(this)

        WebView.setWebContentsDebuggingEnabled(BuildConfig.DEBUG)
        web = WebView(this)
        setContentView(web, ViewGroup.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.MATCH_PARENT))

        val loader = WebViewAssetLoader.Builder()
            .addPathHandler("/assets/", WebViewAssetLoader.AssetsPathHandler(this))
            .build()

        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            allowFileAccess = false
            allowContentAccess = false
            mediaPlaybackRequiresUserGesture = false
            // The page (https://appassets…) talks to the loopback proxy (http://127.0.0.1) - §6.
            mixedContentMode = WebSettings.MIXED_CONTENT_ALWAYS_ALLOW
            userAgentString = "$userAgentString DevConShell/android/${BuildConfig.VERSION_NAME}"
        }

        val origin = "https://appassets.androidplatform.net"
        val injected = "window.DEVCON_SHELL=${Bridge.shellInfo()};window.__devconShell=window.DEVCON_SHELL;"
        if (WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) {
            WebViewCompat.addDocumentStartJavaScript(web, injected, setOf(origin))
        }
        if (WebViewFeature.isFeatureSupported(WebViewFeature.WEB_MESSAGE_LISTENER)) {
            // Only our own asset origin gets window.DevConNative.
            WebViewCompat.addWebMessageListener(web, "DevConNative", setOf(origin)) { _, message, sourceOrigin, isMainFrame, _ ->
                if (isMainFrame && sourceOrigin.toString().trimEnd('/') == origin) message.data?.let { Bridge.onMessage(it) }
            }
        } else {
            web.addJavascriptInterface(object {
                @JavascriptInterface
                fun postMessage(json: String) {
                    runOnUiThread { if (web.url?.startsWith(origin) == true) Bridge.onMessage(json) }
                }
            }, "DevConNative")
        }

        web.webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(view: WebView, request: WebResourceRequest): WebResourceResponse? =
                loader.shouldInterceptRequest(request.url)

            override fun shouldOverrideUrlLoading(view: WebView, request: WebResourceRequest): Boolean {
                val u = request.url
                if (u.host == "appassets.androidplatform.net") return false
                // Proxy URLs opened as pages (e.g. a file link) are downloaded natively instead.
                if (u.host == "127.0.0.1") { downloadProxyUrl(u.toString()); return true }
                try { startActivity(Intent(Intent.ACTION_VIEW, u)) } catch (_: Exception) {}
                return true
            }

            override fun onPageStarted(view: WebView, url: String?, favicon: android.graphics.Bitmap?) {
                if (!WebViewFeature.isFeatureSupported(WebViewFeature.DOCUMENT_START_SCRIPT)) view.evaluateJavascript(injected, null)
            }
        }

        web.webChromeClient = object : WebChromeClient() {
            override fun onShowFileChooser(view: WebView, callback: ValueCallback<Array<Uri>>, params: FileChooserParams): Boolean {
                fileCallback?.onReceiveValue(null)
                fileCallback = callback
                val types = params.acceptTypes?.filter { it.isNotBlank() }?.toTypedArray()?.takeIf { it.isNotEmpty() } ?: arrayOf("*/*")
                try { pickFiles.launch(types) } catch (e: Exception) { fileCallback = null; return false }
                return true
            }
        }

        web.setDownloadListener { url, _, contentDisposition, _, _ ->
            if (url.startsWith(LocalProxy.base)) downloadProxyUrl(url, contentDisposition)
        }

        onBackPressedDispatcher.addCallback(this, object : OnBackPressedCallback(true) {
            override fun handleOnBackPressed() {
                web.evaluateJavascript("(function(){try{return !!(window.__devconBack&&window.__devconBack())}catch(e){return false}})()") { r ->
                    if (r != "true") moveTaskToBack(true)
                }
            }
        })

        if (!DevConApp.prefs.onboarded) {
            startActivity(Intent(this, SetupActivity::class.java))
        }
        if (savedInstanceState == null) web.loadUrl(START_URL) else web.restoreState(savedInstanceState)
    }

    /** Downloads a proxy URL (/p/<id>/v1/...) to Downloads/DevCon. */
    private fun downloadProxyUrl(url: String, contentDisposition: String? = null) {
        val path = url.substringAfter("/p/", "")
        val id = path.substringBefore('/')
        if (id.isEmpty()) return
        Thread {
            try {
                val r = Transfers.download(this, id, "/" + path.substringAfter('/').replace(Regex("([?&])k=[^&]*&?"), "$1").trimEnd('?', '&'), null)
                Bridge.emit("download", r)
            } catch (e: Exception) {
                Log.w(TAG, "download: $e")
                Bridge.emit("download", org.json.JSONObject().put("ok", false).put("error", e.message ?: "failed"))
            }
        }.start()
        @Suppress("UNUSED_VARIABLE") val unused = contentDisposition
    }

    fun runJs(js: String) {
        runOnUiThread { if (::web.isInitialized) web.evaluateJavascript(js, null) }
    }

    override fun onSaveInstanceState(outState: Bundle) {
        super.onSaveInstanceState(outState)
        web.saveState(outState)
    }

    override fun onResume() {
        super.onResume()
        Bridge.emit("resume", org.json.JSONObject())
    }

    override fun onDestroy() {
        Bridge.detach(this)
        web.destroy()
        super.onDestroy()
    }
}
