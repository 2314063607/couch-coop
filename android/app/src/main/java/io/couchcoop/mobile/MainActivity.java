package io.couchcoop.mobile;

import android.app.Activity;
import android.os.Bundle;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.Toast;
import java.io.*;
import java.net.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.GZIPInputStream;

public final class MainActivity extends Activity {
    private WebView web;
    private String origin;
    private File assets;
    @Override public void onCreate(Bundle state) {
        super.onCreate(state);
        assets = new File(getFilesDir(), "assets");
        assets.mkdirs();
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        EditText address = new EditText(this);
        address.setSingleLine(true);
        address.setHint("http://主机IP:13337/?name=玩家名");
        address.setText(getPreferences(0).getString("address", ""));
        Button connect = new Button(this);
        connect.setText("连接主机");
        web = new WebView(this);
        web.getSettings().setJavaScriptEnabled(true);
        web.getSettings().setDomStorageEnabled(true);
        web.getSettings().setAllowFileAccess(false);
        web.getSettings().setAllowContentAccess(false);
        web.setWebViewClient(new WebViewClient() {
            @Override public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                return !sameOrigin(request.getUrl().toString());
            }
            @Override public WebResourceResponse shouldInterceptRequest(WebView view, WebResourceRequest request) {
                return cachedResource(request);
            }
        });
        connect.setOnClickListener(view -> {
            try {
                URL url = new URL(address.getText().toString().trim());
                if (!(url.getProtocol().equals("http") || url.getProtocol().equals("https"))) throw new Exception();
                origin = origin(url);
                getPreferences(0).edit().putString("address", url.toString()).apply();
                web.loadUrl(url.toString());
            } catch (Exception error) { Toast.makeText(this, "请输入完整的主机 HTTP 或 HTTPS 地址", Toast.LENGTH_LONG).show(); }
        });
        root.addView(address); root.addView(connect);
        root.addView(web, new LinearLayout.LayoutParams(-1, 0, 1));
        setContentView(root);
    }
    private static String origin(URL url) { return url.getProtocol() + "://" + url.getHost() + ":" + (url.getPort() < 0 ? url.getDefaultPort() : url.getPort()); }
    private boolean sameOrigin(String value) {
        try { return origin(new URL(value)).equals(origin); } catch (Exception error) { return false; }
    }
    private WebResourceResponse cachedResource(WebResourceRequest request) {
        String address = request.getUrl().toString();
        if (!request.getMethod().equals("GET") || !sameOrigin(address) || request.getRequestHeaders().containsKey("Range")) return null;
        try {
            URL url = new URL(address);
            String path = url.getPath();
            String key;
            // The origin scopes private host resources. The seat's random route is excluded.
            if (path.matches(".*/resources/sha256/[a-f0-9]{64}")) key = origin + path.substring(path.lastIndexOf("/sha256/")) + "?" + Objects.toString(url.getQuery(), "");
            else if (path.matches("/app/.*-[A-Za-z0-9_-]{8,}\\.(js|css|wasm)")) key = address;
            else return null;
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(key.getBytes("UTF-8"));
            StringBuilder hex = new StringBuilder();
            for (byte b : digest) hex.append(String.format("%02x", b & 255));
            File file = new File(assets, hex.toString());
            synchronized (this) {
                if (file.isFile()) { file.setLastModified(System.currentTimeMillis()); return response(file, mime(path)); }
            }
            HttpURLConnection connection = (HttpURLConnection) url.openConnection();
            connection.setConnectTimeout(15000); connection.setReadTimeout(30000);
            connection.setInstanceFollowRedirects(false);
            for (Map.Entry<String,String> header : request.getRequestHeaders().entrySet())
                if (!header.getKey().equalsIgnoreCase("Accept-Encoding")) connection.setRequestProperty(header.getKey(), header.getValue());
            connection.setRequestProperty("Accept-Encoding", "gzip");
            try {
                if (connection.getResponseCode() != 200) return null;
                File temporary = File.createTempFile("asset", ".tmp", assets);
                try {
                    long count = 0;
                    InputStream wire = connection.getInputStream();
                    if ("gzip".equalsIgnoreCase(connection.getContentEncoding())) wire = new GZIPInputStream(wire);
                    try (InputStream input = wire; OutputStream output = new FileOutputStream(temporary)) {
                        byte[] buffer = new byte[65536]; int read;
                        while ((read = input.read(buffer)) != -1) {
                            count += read;
                            if (count > 512L * 1024 * 1024) throw new IOException("Resource too large");
                            output.write(buffer, 0, read);
                        }
                    }
                    synchronized (this) {
                        if (!file.exists() && !temporary.renameTo(file)) throw new IOException("Cannot store asset");
                        prune(file);
                    }
                    String type = connection.getContentType();
                    if (type == null) type = mime(path);
                    return response(file, type.split(";")[0]);
                } finally { temporary.delete(); }
            } finally { connection.disconnect(); }
        } catch (Exception error) { return null; }
    }
    private static String mime(String path) {
        if (path.endsWith(".js")) return "text/javascript";
        if (path.endsWith(".css")) return "text/css";
        if (path.endsWith(".wasm")) return "application/wasm";
        return "application/octet-stream";
    }
    private static WebResourceResponse response(File file, String type) throws IOException {
        Map<String,String> headers = new HashMap<>();
        headers.put("Content-Length", Long.toString(file.length()));
        return new WebResourceResponse(type, null, 200, "OK", headers, new FileInputStream(file));
    }
    private void prune(File keep) {
        File[] files = assets.listFiles((dir, name) -> name.matches("[a-f0-9]{64}"));
        if (files == null) return;
        Arrays.sort(files, Comparator.comparingLong(File::lastModified));
        long total = 0; for (File file : files) total += file.length();
        for (File file : files) {
            if (total <= 512L * 1024 * 1024) break;
            if (!file.equals(keep)) { long length = file.length(); if (file.delete()) total -= length; }
        }
    }
    @Override public void onBackPressed() { if (web.canGoBack()) web.goBack(); else super.onBackPressed(); }
    @Override protected void onDestroy() { web.destroy(); super.onDestroy(); }
}
