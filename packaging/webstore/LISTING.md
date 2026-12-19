# Chrome Web Store listing

Everything the developer dashboard asks for, ready to paste. Package: `release\argus-extension-<version>-webstore.zip`
from `packaging\webstore\pack.ps1`. Images: `packaging\webstore\img\` (see the end).

## Store listing

**Name** (from the manifest): Argus — computer use in this browser

**Summary** (from the manifest, ≤132): Lets the Argus app on this PC operate browser tabs for your AI agent. The
debugging bar shows while it acts; switch off any time.

**Category:** Developer Tools · **Language:** English (add Russian and Ukrainian below as localized descriptions)

**Description (English):**

```
Argus gives AI agents eyes and hands on a Windows PC. This extension is its link to your browser: with it, an agent
connected to Argus (Claude, Codex, Cursor or any MCP client) can read pages as text, click, type, fill forms and
switch tabs — in your real browser, with your signed-in sites.

Requires the free Argus app for Windows. The extension talks only to that app on your own computer; nothing is sent
anywhere else.

You stay in control
• The browser's own "is debugging this browser" bar is shown on every tab the agent controls. Press Cancel and the tab
  is taken away from it.
• Tabs the agent opens are kept together in a cyan "Argus" group, so you see at a glance which ones are its.
• One switch in the side panel turns access off; "Release tabs" gives everything back.
• Running JavaScript in a page and uploading files always ask you first, showing the script or the file and the site.
• Banking, payment, password-manager and account sites are refused by default.
• Closing one of your own tabs asks you first.

See what it does
The side panel shows a live timeline of every step each agent takes on this PC, with its result, grouped by run, with
search and filters — and a Stop button that halts every agent at once.

Why it is fast
Pages are read as a compact text tree with references the agent can act on, not as screenshots, so a task costs a
fraction of the tokens a screenshot loop would.
```

**Description (Russian):**

```
Argus даёт ИИ-агентам глаза и руки на компьютере с Windows. Это расширение связывает его с браузером: агент,
подключённый к Argus (Claude, Codex, Cursor или любой MCP-клиент), может читать страницы как текст, нажимать,
печатать, заполнять формы и переключать вкладки — в вашем настоящем браузере, где вы уже вошли в свои сайты.

Нужно бесплатное приложение Argus для Windows. Расширение общается только с ним на вашем компьютере; никуда больше
данные не уходят.

Вы управляете
• На каждой вкладке, которой управляет агент, браузер показывает свою полосу «отлаживает этот браузер». Нажмите
  «Отмена» — и вкладка отнята у агента.
• Вкладки агента собраны в бирюзовую группу «Argus», свои вкладки видно сразу.
• Один переключатель в боковой панели отключает доступ; «Отпустить вкладки» возвращает всё.
• Запуск JavaScript на странице и загрузка файлов всегда спрашивают вас, показывая скрипт или файл и сайт.
• Банки, платежи, менеджеры паролей и страницы аккаунтов запрещены по умолчанию.

Видно, что он делает
Боковая панель показывает ленту каждого шага каждого агента на этом ПК с результатом, по запускам, с поиском и
фильтрами — и кнопку «Стоп», которая останавливает всех агентов сразу.
```

**Official URL / Homepage:** the public repository or site, once it exists. **Support URL:** its issues page.

## Privacy practices tab

**Single purpose:**

```
Let the Argus app on the user's own computer read and operate browser tabs for an AI agent the user connected to it,
and show the user what the agent does there.
```

**Permission justifications:**

| Permission | Justification |
|---|---|
| debugger | The agent reads pages (accessibility tree, text, screenshots) and acts in them (clicks, typing, scrolling) through the Chrome DevTools Protocol. Chrome shows its debugging bar on every attached tab, and Cancel on it detaches. Only tabs the agent opened, or a tab the user names, are attached. |
| nativeMessaging | The only channel to the Argus app on the same computer, which carries the agent's requests and the results. Nothing else is contacted. |
| tabs | List the user's tabs (titles and addresses) so the agent can pick one the user names, open new tabs, switch and close them. |
| tabGroups | Keep tabs the agent opened together in a labelled "Argus" group, so the user sees which tabs are the agent's. |
| sidePanel | The side panel shows a live log of each agent step, a Stop button for all agents, and the on/off switch. |
| downloads | Report which files a page download saved while the agent worked, so the agent can tell the user where they are. Read-only search; nothing is started or opened by this permission. |
| storage | Remember the on/off switch, and (session storage, cleared with the browser) which tabs are the agent's and the recent activity shown in the panel. |
| alarms | Every 30 seconds: reconnect to the local Argus app if it was restarted or updated, and release tabs the agent has not used for 3 minutes. |

**Remote code:** No, I am not using remote code. (All scripts are in the package; nothing is fetched or evaluated from
the network. Page scripts the agent asks to run go through `Runtime.evaluate` in the page, never in the extension, and
always ask the user first.)

**Data usage — collected data types:** tick **Website content** and **Web history** (tab addresses and titles). Leave
the rest unticked. Add a note in the reviewer field: data goes only to the local Argus app over native messaging.

**Certifications:** tick all three (not sold to third parties; not used for purposes unrelated to the single purpose;
not used for creditworthiness or lending).

**Privacy policy URL:** a public copy of `PRIVACY.md` (GitHub page of the file, or the site).

## Images (packaging\webstore\img\)

| File | Size | Use |
|---|---|---|
| shot-1-working.png | 1280×800 | Screenshot 1: the panel while an agent works |
| shot-2-approval.png | 1280×800 | Screenshot 2: an approval waiting, several agents |
| shot-3-control.png | 1280×800 | Screenshot 3: stopped, one switch to turn it off |
| promo-small.png | 440×280 | Small promo tile (required) |
| promo-marquee.png | 1400×560 | Marquee promo tile (optional) |

Store icon: `extension\icons\128.png`.

## Reviewer notes (Test instructions field)

```
The extension needs the Argus app for Windows (it connects to it through native messaging). Without it the side
panel shows "Argus is not set up" with install steps. To test: install Argus from <release URL>, run install.ps1,
open the side panel, then in any MCP client connected to Argus ask the agent to open example.com and read it.
```

## The extension id

The store assigns the item a new id (the side-loaded build keeps `dfoocgbldkhfdloamimmdkingidpanpp` through the
manifest `key`). Once the draft item exists, add its id to `ExtensionIds` in `src\Argus\Safety\Config.cs`, so the
native-messaging host lets both builds connect, and ship that Argus build before or with the store release.
