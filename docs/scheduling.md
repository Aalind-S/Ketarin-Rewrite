# Scheduling and connection settings
Preferences > Global settings > Scheduling is disabled by default. Choose Daily (default) with local HH:mm time, or an interval in minutes. Choose check/update, select profiles (Select all or Clear all), and apply.

Ketarin must remain running; it can be minimized to tray. Busy operations and editors delay the schedule. Scheduling does not install updates automatically or create a Windows Task Scheduler service.

In Settings → Downloads, **Parallel update checks** defaults to 4 and **Parallel downloads** defaults to 2. Both accept 1–20 and can be overridden per profile. An existing Parallel jobs value carries over to downloads. Check uses the check limit. Update and Force download use the download limit. Mixed queues count running jobs against the next action’s limit. Segments per file are independent.

The global download speed limit is in KiB/s (0 = unlimited). External tools and browser transfer paths may not use the internal rate limiter.

Retries, connection timeout and detailed network logging help diagnose slow sources. The internal HTTP client staggers TCP attempts to alternate DNS addresses; it does not permanently hardcode a server IP.
