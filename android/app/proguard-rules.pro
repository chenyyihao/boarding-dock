# Keep JavaScript interface & widget classes intact
-keepclassmembers class io.github.chenyyihao.boardingdock.MainActivity$AndroidWebBridge {
    @android.webkit.JavascriptInterface <methods>;
}
