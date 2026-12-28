# WinDesk (فورک Dextop) — اصلاح خطای بیلد GitHub Actions

## خطا

```
MainActivity.kt:1682 Unresolved reference 'error'
MainActivity.kt:1683 Unresolved reference 'onError'
MainActivity.kt:1684 Unresolved reference 'errorContainer'
MainActivity.kt:1685 Unresolved reference 'onErrorContainer'
Book.kt:90 Unresolved reference 'error'
```

## علت

هر پنج خطا از یک خانواده‌اند: رنگ‌های نقش «خطا» (error) در `ColorScheme` متریال ۳.
بقیه نقش‌های همان `ColorScheme` (مثل `primary` و `surface`) در همان فایل‌ها بدون
مشکل حل می‌شوند، ولی نقش‌های error در بیلد GitHub Actions با
`material3:1.5.0-alpha18` حل نمی‌شوند. این کد از خود Dextop آمده و ربطی به
حالت ویندوز WinDesk ندارد.

## اصلاح

رنگ‌های error دیگر از `ColorScheme` خوانده نمی‌شوند؛ همان مقادیر استاندارد
Material 3 (پالت پایه) مستقیم نوشته شده‌اند، جدا برای حالت تیره و روشن:

- تیره: error ‏`#FFB4AB`، onError ‏`#690005`، errorContainer ‏`#93000A`،
  onErrorContainer ‏`#FFDAD6`
- روشن: error ‏`#BA1A1A`، onError ‏`#FFFFFF`، errorContainer ‏`#FFDAD6`،
  onErrorContainer ‏`#410002`

فایل‌های تغییرکرده:

1. `android/app/src/main/kotlin/moe/n4tsu/dextop/MainActivity.kt`
   — چهار نقش error در نقشه رنگ داینامیک که به سمت Flutter می‌رود.
2. `android/app/src/main/kotlin/moe/n4tsu/dextop/plasma/Book.kt`
   — رنگ «negative» پالت Desktop Book.
3. `android/cardex/src/main/kotlin/moe/n4tsu/cardex/CarDexActivity.kt`
   — همان الگو در ماژول cardex هم بود؛ برای اینکه بعد از رد شدن ماژول app
   دوباره همان‌جا گیر نکند، آن هم اصلاح شد.

کل پروژه برای همین الگو جست‌وجو شد و دیگر هیچ ارجاعی به نقش‌های error در
`ColorScheme` نمانده است. سمت Flutter دست نخورده و همان کلیدها و مقادیر را
می‌گیرد؛ فقط رنگ error دیگر از رنگ داینامیک گوشی نمی‌آید و ثابت استاندارد است.

## روش اعمال

- `WinDesk_Fork_Fix_Files.zip` — فقط سه فایل اصلاح‌شده با همان مسیرهای داخل
  پروژه؛ در ریپوی `Roa1375/windesk` جایگزین و پوش کن تا Actions دوباره بیلد کند.
- `WinDesk_Fork_Dextop_Fixed.zip` — کل فورک با همین اصلاح، اگر خواستی یکجا
  جایگزین کنی.

## وضعیت کامپایل (صادقانه)

- عبارت‌های اصلاح‌شده جدا با kotlinc کامپایل شدند و صفر خطا دادند.
- بیلد کامل APK اینجا انجام نشد (پروژه Flutter است و Flutter/Gradle کامل اینجا
  نیست)؛ نتیجه نهایی با اجرای بعدی GitHub Actions مشخص می‌شود. اگر خطای دیگری
  آمد، همان لاگ را بفرست تا اصلاح شود.
