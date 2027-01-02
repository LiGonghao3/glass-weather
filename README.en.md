<div align="center">

<img src="design/images/app-icon.png" width="96" alt="Glass Weather icon">

# Glass Weather

**A liquid-glass weather card for the Windows desktop.**
It refracts whatever is behind it in real time, blends several weather models, and corrects them on your own PC with measurements taken near you.

[简体中文](README.md) · [Download](https://github.com/LiGonghao3/glass-weather/releases/latest) · [Changelog (Chinese)](CHANGELOG.md) · [FAQ](#faq) · [Report a problem](https://github.com/LiGonghao3/glass-weather/issues)

![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011-0078D4)
![License](https://img.shields.io/badge/license-MIT-green)
![Version](https://img.shields.io/github/v/release/LiGonghao3/glass-weather?label=version)

<img src="design/images/card-bangkok.en.png" width="880" alt="The card closed and open: Bangkok, thunderstorm">

<table>
<tr>
<td><img src="design/images/card-losangeles.en.png" alt="Los Angeles, clear, wind advisory"></td>
<td><img src="design/images/card-stuttgart.en.png" alt="Stuttgart, snow, snowfall warning"></td>
</tr>
</table>

<sub>Rendered by the app itself, with made-up weather</sub>

</div>

---

## Contents

- [What it is](#what-it-is)
- [Features](#features)
- [How it works](#how-it-works)
  - [Blending many sources](#blending-many-sources)
  - [Local learning: why it gets better over time](#local-learning-why-it-gets-better-over-time)
  - [Weather warnings](#weather-warnings)
  - [Liquid glass](#liquid-glass)
  - [Lightweight](#lightweight)
- [Requirements](#requirements)
- [Install](#install)
- [Getting started](#getting-started)
- [Recommended: add a weather API key](#recommended-add-a-weather-api-key)
- [Using it](#using-it)
- [Data and privacy](#data-and-privacy)
- [FAQ](#faq)
- [Report a problem](#report-a-problem)
- [Contributing](#contributing)
- [Credits and data sources](#credits-and-data-sources)
- [License](#license)

---

## What it is

Glass Weather is a desktop weather widget for Windows: a rounded card of liquid glass that by default sits above the wallpaper and desktop icons and below every window.

What sets it apart from an ordinary weather app:

- **Real liquid glass.** The card is not a translucent picture. The graphics card computes a piece of glass for every frame: the wallpaper, windows and videos behind it are blurred, bent at the edges and split into fine coloured fringes. Drag it and it stretches and springs back like jelly.
- **No bet on a single source.** Every number comes from seven global weather models, high-resolution regional models, official weather services and measurements at nearby airports, and the card shows how far they disagree.
- **It learns at your place, not on a server.** The widget checks each forecast against measurements from an airport near you, learns how each source is usually off there, and takes that error out. All of it happens on your PC; nothing is uploaded.
- **Every improvement is backtested.** A change to the algorithm ships only after it has reduced the error at airports on six continents.
- **Light.** The app itself is about 3 MB and uses about 60 MB of memory; the learned data is a few hundred KB per airport. While nothing moves behind the card, it uses almost no CPU.

## Features

| | |
|---|---|
| 🌡️ **Now and next** | Current weather, feels-like temperature, humidity, air quality; hourly and 7-day forecast |
| 🌧️ **Rain and snow** | Minute-by-minute precipitation for the next 2 hours (China only, needs a QWeather key), "Rain in about X min" |
| ⚠️ **Weather warnings** | Read directly from the national weather services, shown by colour level |
| 🔔 **Notifications** | A Windows notification for orange and red warnings, and when rain or snow is on the way |
| 📍 **Several places** | Search by name or enter coordinates; switch with the mouse wheel or a click |
| 🧊 **Liquid glass** | Refraction, dispersion and blur on the GPU, elastic when dragged; five adjustable effects, light and dark |
| 🪟 **Desktop layer** | On the desktop, or always on top with click-through |
| 🌐 **Languages** | English, Deutsch, Español, Français, 日本語, 한국어, 简体中文, 繁體中文 |
| 📏 **Units** | °C / °F, five wind units, three pressure units, 12- or 24-hour clock; matched to your language and region, or chosen by hand |
| 🪶 **Lightweight** | About 3 MB, about 60 MB of memory, almost no CPU while nothing moves |
| 🔒 **Local first** | No account, no ads, no telemetry; learned data stays on your PC |

## How it works

### Blending many sources

On every refresh, for each place:

1. **Fetch.** These kinds of sources are asked at the same time:

   | Kind | Sources | Notes |
   |---|---|---|
   | Global models | ECMWF, GFS, ICON, JMA, UKMO, Météo-France, GEM | Through Open-Meteo; free, worldwide |
   | High-resolution regional models | AROME, ICON-D2, HRRR, MSM and others | Only inside their area, 1–5 km resolution |
   | Official services | Hong Kong Observatory, US NWS, German DWD | Only inside their area |
   | Airport measurements | METAR | Airports within 60 km, used for "now" |
   | Optional commercial services | QWeather, OpenWeatherMap, Tomorrow.io, WeatherAPI | One vote each once you enter a key; QWeather also provides minute-by-minute precipitation in China |

2. **Remove duplicates.** Several products of the same model count as one vote, so its error is not counted twice.
3. **Vote with equal weight.** In backtests, giving some sources a higher weight by experience was 15–20% worse than equal weights, so each source gets one vote by default.
4. **Drop outliers.** A single source with an absurd number is left out. Real disagreement between sources is kept and shown on the card as the spread.
5. **One failure changes little.** A source that fails is named at the bottom of the card, and the numbers do not jump because of it.

The Sources page in the settings lists each source's current reading, its weight and the correction learned for your place:

<img src="design/images/settings-sources.en.png" width="640" alt="The Sources page in the settings: temperature, weight and correction of each source (demo data)">

The full design is described in [docs/README.md](docs/README.md) (Chinese).

### Local learning: why it gets better over time

**The problem: every model has its habits in every place.** The grid cells of a weather model are several to dozens of kilometres wide, which flattens hills, cities and coastlines. At a given spot a model is therefore regularly too cold or too warm. Chances of rain are usually too high: of the hours for which the models said 50%, only about 27% were wet.

**The approach: use nearby measurements as the answer and keep correcting.**

1. The widget finds the airport nearest to you (within 200 km). Airports publish a standard weather report (METAR) every half hour to hour, the most widespread and reliable public measurements there are.
2. Every 3 hours it notes what each source forecasts for that airport.
3. When the measurements arrive, it compares them and learns each source's **temperature error** and **rain-chance error** at this place, for each forecast range. Older data fades (21 days for temperature, 45 days for rain), so it follows the seasons.
4. The next forecast has these errors taken out before the sources are blended. Sources that do better at your place get somewhat more weight for temperature.
5. **It is used only where it helps.** For each forecast range, the corrected error must be smaller than the uncorrected one, otherwise the correction stays off. The larger the difference in altitude, the smaller the correction; with unknown altitude there is none.

**Results (backtest on six continents):**

| Situation | Temperature error | Rain chance (Brier score) |
|---|---|---|
| You are close to the airport | about −15% | about −27% |
| Elsewhere (using what was learned at the nearest airport) | about −4% to −7% | about −17% |

Learning starts with the first refresh and usually takes effect after two days to a week. Methods and data are in [docs/](docs/README.md) (Chinese).

### Weather warnings

Warnings are read directly from the official feeds that national weather services have registered with the World Meteorological Organization (CAP, the international standard). No key is needed. The widget works out on your PC which warnings cover your place and shows them as red, orange, yellow or blue. Click a warning to open the weather service's page in your browser. About 72 countries and regions are covered, including the United States, Canada, Germany, China and South Korea. The United Kingdom, France, Italy, Japan, India and Australia, among others, have no warnings yet; all other weather data works there as usual. The full list is in [docs/alerts.md](docs/alerts.md) (Chinese).

Warnings are shown in the language the issuing service publishes; those from mainland China and Hong Kong are translated into the app's language.

### Liquid glass

What is behind the card keeps moving, and so does the glass:

<img src="design/images/glass-live.en.webp" width="720" alt="Animation: hot-air balloons drift behind the card, blurred and refracted, with coloured fringes at the edges">

It stretches and springs back like jelly when dragged:

<img src="design/images/glass-jelly.en.webp" width="720" alt="Animation: the card is swung back and forth, deforms with the speed and springs back when it stops">

Click to open and close:

<img src="design/images/glass-unfold.en.webp" width="420" alt="Animation: a click opens the card to the hourly and 7-day forecast, another click closes it">

**What you see**

| Effect | Looks like |
|---|---|
| Blur | The background as if through frosted glass; the text stays readable |
| Refraction | The closer to the rounded edge, the more the background bends, like thick glass |
| Dispersion | Red and blue separate at the edge into thin coloured fringes |
| Elasticity | The card stretches with the speed of the drag and springs back; the faster, the more |
| Soft shadow | A faint shadow, so the edge stays visible on light wallpapers |

Blur, refraction, dispersion, tint and darkening can be adjusted under Appearance, down to something close to ordinary frosted glass.

**How it is done**

The glass is not a screenshot pasted on a window but a live graphics pipeline:

1. **Look only at what is behind.** The screen image comes from Windows' DXGI Desktop Duplication. Only the area behind the card is used, only the parts that changed are processed, and everything stays on the graphics card.
2. **Blur.** A separable Gaussian blur, two passes at half resolution.
3. **Compose.** The shader uses the distance field of a rounded rectangle to know how far each pixel is from the edge, which sets the refraction and the separation of red and blue. Tint, shadow and the card's content go on top.
4. **Present.** DirectComposition hands the result, with transparency, straight to the system's compositor instead of using a classic layered window.

The widget is a native Windows program (C# / .NET, Win32, Direct3D 11) without an embedded browser.

**Screenshots and recordings**

The card shows up in screenshots, recordings and screen sharing. It leaves itself out only when it reads the screen behind it, so the glass never sees itself. When you share your whole screen in a meeting, others see the card and the place on it; press the shortcut to hide it first.

### Lightweight

A widget that is always there should be easy to forget.

**Disk space**

| Item | Size | Notes |
|---|---|---|
| The widget | about 3.4 MB | All program files of the widget and the settings window |
| Installer | about 73 MB (about 210 MB installed) | The rest is the bundled .NET runtime, so you need not install it, and a copy of the package kept for incremental updates |
| Learned data | about 0.2–0.5 MB per airport | Each place learns from its nearest airport only; above 20 MB in total, the data unused for longest is removed |
| Other data | about 1 MB | Settings, weather cache, log (at most 1 MB) |

**Resources**

| Situation | Use |
|---|---|
| Nothing moves behind the card (most of the time) | No redrawing, almost no CPU |
| A video or game behind the card | At most 60 frames a second, about 5–6% of one CPU core; about 2–4% at the optional 30 frames |
| Hidden, fully covered, screen locked, asleep | Screen capture stops |
| Memory | About 55–75 MB in Task Manager, plus about 50 MB of graphics memory |
| Network | Your default location refreshes every 15 minutes, others every hour; local learning fetches airport data every 3 hours |

## Requirements

- Windows 10 (version 2004 or later) or Windows 11, 64-bit
- A graphics card with Direct3D 11
- An internet connection
- No administrator rights and no separate .NET installation

## Install

### Download

1. Open [Releases](https://github.com/LiGonghao3/glass-weather/releases/latest) and download `GlassWeather-win-Setup.exe`.
2. Double-click it. There is nothing to choose: a few seconds later it is installed in `%LOCALAPPDATA%\GlassWeather`, "Glass Weather" is in the Start menu and the widget is running.

Your browser or Windows may warn you the first time, see [FAQ → Download and install](#download-and-install).

**To install on another drive**, type `cmd` in the address bar of the folder with the installer, press Enter and run `GlassWeather-win-Setup.exe --installto D:\Apps\GlassWeather`.

**Without installing**: download `GlassWeather-win-Portable.zip`, extract it anywhere and run `Glass Weather.exe`. The portable version updates itself too. It adds no entry to Windows' installed apps; to remove it, delete the folder.

### Update

Updates are automatic. The widget checks once a day, downloads a new version in the background and then shows a notification. Click it to open Settings → About, then click "Update and restart". If you ignore it, the update is installed the next time the widget starts.

To turn this off: Settings → About → "Check for updates automatically". "Check for updates" on the same page checks by hand.

### Uninstall

Windows Settings → Apps → Installed apps → Glass Weather → Uninstall, or Settings → General → "Uninstall" in the widget. Both open the same dialog:

- By default only the program, its shortcuts and the startup entry are removed. Your locations, settings and learned data stay in `%APPDATA%\glass-weather` and are used again if you reinstall.
- With "Also delete locations and settings" ticked, it asks once more and then deletes them too. This cannot be undone.

## Getting started

1. **Add a place.** The settings window opens on the first start. Search for a name, or paste coordinates.
2. **Pick your default location.** Click ★ to put the place you look at most first.
3. **Put it where you like.** Drag the card; it snaps to the edges of the screen.
4. **(Recommended) Add a free API key.** It gives the blend one more source; the steps are in the [next section](#recommended-add-a-weather-api-key).

## Recommended: add a weather API key

Everything essential works without a key. A free key from a weather service adds one more independent forecast to the blend, and the widget learns and corrects its errors at your nearest airport like those of any other source.

We suggest **WeatherAPI.com**: it is free, needs no credit card and takes a few minutes. **OpenWeatherMap** is a good second one. You can use both.

### Get a WeatherAPI.com key

<img src="design/images/settings-keys.en.png" width="560" alt="API platforms on the Sources page of the settings, with the key field of WeatherAPI.com open">

1. **Open the website.** Go to Settings → Sources → API platforms and click "Get a key" under WeatherAPI.com. Your browser opens [their site](https://www.weatherapi.com/my/). Sign up, or log in if you have an account.
2. **Copy the key** from your dashboard.
3. **Paste it into the widget.** Click "Add key" next to WeatherAPI.com, paste the key and click Save. The widget tests it right away; "Connected" means it works.

### Get an OpenWeatherMap key

The steps are the same: "Get a key" under OpenWeatherMap opens [their key page](https://home.openweathermap.org/api_keys). Two differences:

- Confirm your email address after signing up. A new key can take **up to two hours** to start working, and until then the test fails.
- The free plan is enough. You do **not** need the separate One Call subscription, which asks for payment details.

### Good to know

- **Usage.** With the PC on all day and the default 15-minute refresh, your default location takes about 3,100 WeatherAPI.com requests a month and each further location about 1,000. The free plan allows 100,000. OpenWeatherMap needs twice as many requests and allows 1,000,000. Limits as of December 2026: [WeatherAPI.com](https://www.weatherapi.com/pricing.aspx), [OpenWeatherMap](https://openweathermap.org/price).
- **Forecast range.** The free plans reach 3 days (WeatherAPI.com) and 5 days (OpenWeatherMap). Later days come from the other sources.
- **If a service stops answering** or you reach its limit, the card lists it as missing and the other sources carry on.
- **Keep your keys to yourself.** Do not post them in screenshots or issues. They are stored encrypted on your PC and are not part of exported settings, so enter them again on a new PC.
- **In China, use QWeather instead.** It adds minute-by-minute precipitation for the next 2 hours, which covers China only, and rain notifications about 30 minutes ahead. It needs an API Host as well as a key; the [Chinese README](README.md#推荐添加天气-api-key) has the steps.

## Using it

### The card

| Action | Result |
|---|---|
| Click | Open / close. If the screen is too small, the open card gets shorter and moves up; scroll to see the rest. Closing puts it back |
| Mouse wheel, dots at the top right | Switch places |
| Drag | Move; snaps to the edges of the screen |
| Right-click | Refresh, lock position, layer, click-through, reset position, settings, hide |
| `Ctrl+Alt+W` | Show / hide. Settings → General offers other combinations, or None |

### Layer

- **On the desktop** (default): above the wallpaper and desktop icons, below all windows. With Win+D or "Show desktop" the card comes to the front, and goes back when you switch to a window.
- **Always on top**: above all windows. With **click-through**, clicks reach what is under the card, and it fades while the pointer is over it.

### Tray menu

Show / hide, lock position, layer, click-through, refresh, settings, start with Windows, reset position, exit.

### Settings

| Page | Contents |
|---|---|
| Locations | Search, coordinates (decimal or degrees, minutes, seconds), order, default location |
| Sources | State and local correction of each source, API platforms (QWeather, OpenWeatherMap, Tomorrow.io, WeatherAPI), clear learned data |
| Appearance | Glass effects (blur, refraction, dispersion, tint, darken), light / dark / system |
| General | Language, units, 12- or 24-hour clock, layer, weather notifications, start with Windows, export / import settings, diagnostics, uninstall |
| About | Version, updates, data sources and licences |

### Command line

| Argument | Effect |
|---|---|
| `--layer=desktop\|top` | Switch the layer |
| `--reset-position` | Move the card back to its default position |

If the widget is already running, the arguments go to that one; no second copy starts.

## Data and privacy

- **No personal data is collected.** No account, no telemetry, no ads.
- **Only what is needed is sent.** Weather requests contain the coordinates of your places (and of nearby airports); a place search sends the text you typed. Warning feeds are downloaded per country without your coordinates. The one exception is the US NWS, which is asked by coordinates. Update checks go to GitHub, or to jsDelivr if GitHub cannot be reached.
- **Learned data stays on your PC**, in `%APPDATA%\glass-weather\`. Updating or reinstalling keeps it. It is deleted only if you tick "Also delete locations and settings" when uninstalling, or clear it in the settings.
- **API keys are encrypted** with Windows DPAPI, so only your account on this PC can read them. Exported settings do not contain keys.
- **Crashes are not reported automatically.** After a crash the widget notes the app version, Windows version, kind of error and function names on your PC only, without places, keys or file paths. On the next start it tells you; "Report" opens a filled-in GitHub page and you decide whether to submit it.
- **Files are written safely**: every save is atomic with a backup, and a damaged file is restored automatically.

## FAQ

### Download and install

> The app has no code signature yet, so Windows and antivirus programs do not know it and may warn about it or block it.

| What happens | What to do |
|---|---|
| The browser says the file "isn't commonly downloaded" or may be harmful | Edge: **…** next to the download → Keep → Keep anyway. Chrome: Keep |
| "Windows protected your PC" | Click "More info" → "Run anyway". It will not ask again |
| "Smart App Control blocked…" without "Run anyway" | Windows Security → App & browser control → Smart App Control settings → Off. This lowers Windows' protection, and some versions of Windows cannot turn it on again |
| An antivirus program reports or deletes a file | Unsigned programs are often reported by mistake. Add `%LOCALAPPDATA%\GlassWeather` (or the folder of the portable version) to its exclusions and install again |
| The portable version does nothing, or cannot find the settings program | It was started from inside the zip file. Choose "Extract all" first, then run the extracted program |
| Updates fail | Usually GitHub cannot be reached; the widget tries again after a few hours. You can also click "Check for updates" later, or download the new installer from Releases and run it. Your settings are kept |

### Display and use

| What happens | What to do |
|---|---|
| No tray icon on the taskbar | Windows 11 puts the icons of new programs under **^** at the bottom right. Drag it onto the taskbar to keep it visible |
| The widget is gone | Press the shortcut (`Ctrl+Alt+W` by default), or tray icon → Show Widget. If it is off the screen, use Reset Position |
| The widget is missing from a recording | Some recorders read the screen the same way the card reads what is behind it (DXGI desktop duplication), and the card leaves itself out there. Use another capture method or program |
| NVIDIA App says Glass Weather is preventing desktop recording | A problem in 0.4.2 and earlier; update to a newer version |
| Icons under the card cannot be clicked | Choose "Always on top" and turn on "Click-through" |
| The widget closed by itself | Start it again and click the notification, or go to Settings → About → Last crash → Report, and submit the GitHub page (needs a GitHub account) |

### Weather data

| What happens | Why / what to do |
|---|---|
| The card says "N sources missing" | Those sources failed for the moment. The others are blended as usual, and the next refresh usually fixes it |
| The numbers differ from another weather app | The widget blends many sources and corrects them locally, so it matches no single one |
| The correction seems to do nothing at first | Local learning needs two days to a week of measurements |
| No airport nearby | Without an airport within 200 km there is no local correction, only the blend |
| No notification before rain | In China with a QWeather key you are told about 30 minutes ahead. Otherwise only when rain is very likely within the next 4 hours: it would rather miss some than cry wolf. There are no rain notifications between 22:00 and 07:00 |
| No minute-by-minute precipitation | It needs a QWeather key and covers China only |
| The test of a new key fails | Check that the whole key was copied. A new OpenWeatherMap key can take up to two hours to start working. For QWeather, also check the API Host, that the credential type is API KEY, and that no app restriction is set |

### Data and settings

| Question | Answer |
|---|---|
| How do I move to another PC? | Settings → General → Export, then Import on the new PC (API keys are not included and must be entered again) |
| How do I restart the learning? | Settings → Sources → Clear learned data |
| Where are the files? | `%APPDATA%\glass-weather\`; Settings → General → "Open data folder" |

## Report a problem

1. Settings → General → Diagnostics → Copy.
2. Open a new issue under [Issues](https://github.com/LiGonghao3/glass-weather/issues), paste the diagnostics, and describe what happens and how to reproduce it. English is fine.
3. If useful, attach `native.log` from the data folder.

## Contributing

Building, tests, project structure and debugging tools are described in [CONTRIBUTING.md](CONTRIBUTING.md), the algorithms and backtests in [docs/](docs/README.md), and the interface rules in [design/](design/README.md). These documents are in Chinese.

## Credits and data sources

- Model data: [Open-Meteo](https://open-meteo.com/) (CC BY 4.0) and the national weather services whose models it collects
- Airport measurements: [Aviation Weather Center](https://aviationweather.gov/) (METAR)
- Official services: Hong Kong Observatory, US National Weather Service (NWS), Deutscher Wetterdienst (DWD, through Bright Sky)
- Weather warnings: national weather services, through the CAP feeds registered with the [WMO Severe Weather Information Centre](https://severeweather.wmo.int/)
- Place search: [OpenStreetMap](https://www.openstreetmap.org/copyright) (ODbL, through Nominatim and Photon), Open-Meteo Geocoding (GeoNames)
- Optional commercial services: QWeather, OpenWeatherMap, Tomorrow.io, WeatherAPI (under their own terms)
- Boundaries: Natural Earth, geoBoundaries

## License

[MIT](LICENSE)
