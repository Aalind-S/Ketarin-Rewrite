# Browser rendering and downloads
The rewrite uses the installed Edge WebView2 Evergreen Runtime; it is not bundled.

- On a URL variable, enable Render with WebView2 and set Wait (seconds) for rendering delay.
- On a URL job, enable Use WebView2 for web requests for the file download. Individual variables may still use ordinary HTTP.
- Variable retrieval supports GET and POST (form, JSON and raw bodies) plus custom headers. Configure them through Request in the variable editor. WebView2 manages cookies. Custom requests block cross-origin navigation and do not automatically retry HTTP 403; verify access with a normal browser GET and retry manually. Package downloads still use GET.
- For an ordinary browser GET without custom headers, if access is denied with HTTP 403, Ketarin may display a verification window. Complete the site's ordinary access procedure, then Continue. Reload repeats navigation. The wait timer is not a way to override rejected requests.
- Cookies and session data are shared in WebView2 beside the application. Once used, a blank WebView2 controller stays open until Ketarin exits so session cookies survive between requests. Do not publish or share that directory.

Browser downloads use the browser's download events; update detection depends on available metadata and configured values/checksums. If access cannot be verified before timeout, retry after authorized access is established. Not every site supports automated downloads.
