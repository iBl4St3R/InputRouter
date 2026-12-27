# InputRouter

Jedna klawiatura i mysz do dwóch komputerów z Windows. Ikona koło zegara: niebieska = ten komputer, czerwona = drugi. Przełącza Scroll Lock.

- `InputRouter.exe` – program w zasobniku (ustawienia: `%APPDATA%\InputRouter\config.ini`)
- Opcje → „Zainstaluj na drugim komputerze…" – wysyła exe przez SSH i zakłada tam usługę `InputRouterAgent`
- Na drugim komputerze: `--uninstall-agent` (jako administrator) usuwa usługę; log: `C:\Program Files\InputRouter\agent.log`
- Połączenie: TCP 24850, szyfrowane wspólnym kluczem, zapora wpuszcza tylko sieć lokalną

Budowanie: `dotnet build InputRouter.csproj -c Release -o dist`
Aktualizacja: Zakończ działający program i odpal `dist\InputRouter.exe` – sam podmieni wersję w `C:\Program Files\InputRouter`.
Testy (na ok. 2 s przejmują klawiaturę i mysz): `dotnet run --project tests`
