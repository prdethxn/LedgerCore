Output assets/demo.gif

Set Shell "zsh"
Set FontSize 15
Set Width 1200
Set Height 680
Set Theme "Catppuccin Mocha"
Set Padding 20
Set TypingSpeed 35ms

# Silently start Postgres + Release API in background and clear terminal before recording
Hide
Type "mkdir -p assets && lsof -ti:5140 | xargs kill -9 2>/dev/null || true"
Enter
Sleep 1s
Type "docker compose up -d && (cd LedgerCoreAPI && ASPNETCORE_ENVIRONMENT=Production ConnectionStrings__DefaultConnection='Host=localhost;Port=5432;Database=led;Username=myuser;Password=mysecretpassword;Maximum Pool Size=200' dotnet run -c Release --no-launch-profile --urls http://127.0.0.1:5140 >/dev/null 2>&1 &) && sleep 5 && clear"
Enter
Sleep 8s
Show

Type "echo '--- 1. Testcontainers Integration Suite (Oversells, Deadlocks, Idempotency) ---'"
Enter
Sleep 500ms

Type "dotnet test --nologo -v minimal"
Enter
Sleep 55s

Type "echo '--- 2. Hot-SKU Flash Sale Load Test (50 VUs, 3 Hot SKUs) ---'"
Enter
Sleep 500ms

Type "k6 run --no-thresholds --vus 50 --duration 5s k6/hot-sku-load.js"
Enter
Sleep 9s

Hide
Type "lsof -ti:5140 | xargs kill -9 2>/dev/null || true"
Enter
Sleep 1s
