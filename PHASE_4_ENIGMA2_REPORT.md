# PHASE_4_ENIGMA2_REPORT — تكامل Enigma2 في MouadDVB

تاريخ: 2026-11-14. النطاق: المرحلة 4 (Enigma2) — المرحلة الأخيرة من مصادر الموالِف.

## الفكرة والبنية

جهاز Enigma2 (Vu+/OpenATV…) **يلتقط على موالِفه الخاص** ويوفّر:
- **OpenWebif** (منفذ 80): واجهة JSON — اسم الجهاز، الباقات (bouquets)، والخدمات (قنوات) داخلها.
- **بثّ** (منفذ 8001): `http://الجهاز:8001/<مرجع-الخدمة>` يبثّ القناة الحيّة كـ MPEG-TS.

لذلك Enigma2 في MouadDVB = **مصدر قنوات جاهزة عبر HTTP**، لا موالِف RF ولا فحص. وبما أن استقبال HTTP مثبّت ومُختبَر في Network-TS، **أعدت استخدامه** بدل كتابة مسار جديد:

```
OpenWebif (قائمة القنوات) → اختيار قناة → http://box:8001/<ref>
   → NetworkTsTuner (استقبال HTTP، موسوم sourceKind="enigma2")
   → نفس خط المحرك: demux/PSI/PES/EPG/BISS/MD-API/تسجيل/Timeshift (دون تغيير)
```

## الملفات

| الملف | الدور |
|------|------|
| `src/NOVA.DVB/Enigma2Models.cs` | جديد: `Enigma2Service` (اسم/مرجع/رابط)، `Enigma2Bouquet`. |
| `src/NOVA.DVB/Enigma2Client.cs` | جديد: OpenWebif — `AboutAsync`/`BouquetsAsync`/`ServicesAsync`/`ChannelsAsync` وبناء رابط البث؛ تحليل JSON نقيّ قابل للاختبار. |
| `src/NOVA.DVB/NetworkTsTuner.cs` | إضافة متوافقة: وسيط `sourceKind` اختياري (افتراضي "networkts"؛ "enigma2" يضبط الوسم فقط) — لا إعادة كتابة. |
| `src/NOVA.DVB/TunerManager.cs` | `Enigma2 => new NetworkTsTuner(url, "enigma2")`. |
| `src/NOVA.DVB.Host/Program.cs` | أمر `enigma2Load {host,webPort,streamPort}` → حدث `enigma2Services`. |
| `design/src/native.js` | تفعيل بطاقة Enigma2 + لوحة (عنوان الجهاز/المنافذ، تحميل القنوات، قائمة الاختيار، مراقبة حيّة). |
| `design/src/i18n-mouad.js` | سلاسل عربية. |
| `tests/NOVA.Tests/Enigma2Tests.cs` | اختبارات تحليل About/Bouquets/Services (مع تخطّي الفواصل) وبناء الرابط. |
| `tests/NOVA.Tests/TunerManagerTests.cs` | اختبار أن Enigma2 يُنشئ موالِف شبكة موسوماً "enigma2". |

**لم يُمَس**: BDA/DirectShow، SatIpTuner، مسار فك التشفير، أو خط المعالجة المشترك.

## الاستخدام
الإعدادات ← «مصدر الموالِف» ← Enigma2: أدخل عنوان الجهاز (ومنفذي الويب/البث إن اختلفا) ← «تحميل القنوات» ← اختر قناة ← تُبثّ عبر المحرك. القطع يوقف المصدر الشبكي.

## الصدق في الاختبار
- الواجهة بُنيت وتمرّ على فحص الصياغة؛ **لم تُختبر بصرياً**.
- C# يُجمَّع (نفس بنية المرحلة 3 التي جُمِّعت بنجاح في CI)؛ أضفت اختبارات تحليل OpenWebif، لكن **لم أبنِ/أشغّل C# هنا** ولا جهاز Enigma2 حقيقي — أول تشغيل CI + تجربتك على جهازك هما التأكيد.
- التقاط الخدمات يعتمد تفعيل OpenWebif على الجهاز (مفعّل افتراضياً في OpenATV). بعض الأجهزة تضع البث على منفذ مختلف — غيّره في اللوحة.

**هذه آخر مراحل مصادر الموالِف (BDA / Network-TS / SAT>IP / Enigma2).**
