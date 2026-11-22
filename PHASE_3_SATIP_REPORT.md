# PHASE_3_SATIP_REPORT — تكامل SAT>IP في MouadDVB

تاريخ: 2026-11-14. الأساس: MouadDVB 1.3.0 بعد المرحلتين 2 و2.1.
النطاق: المرحلة 3 (SAT>IP) فقط. **لم تبدأ** المرحلة 4 (Enigma2).

---

## 1. كيف تم الاختبار، بصدق

- **الواجهة (JavaScript/CSS)**: بُنيت فعلاً عبر `python3 design/build.py`، والحزمة المدمجة في `index.html` تمرّ على `node --check` دون أخطاء. **لم تُختبر بصرياً داخل WebView2** على Windows.
- **كود C#**: لا يوجد .NET ولا Windows في بيئة العمل. راجعت الكود سطراً بسطر ووازنت الأقواس والاستيرادات، وكتبت اختبارات وحدة + اختباراً شاملاً بخادم RTSP وهمي، لكن **لم أبنِ C# ولم أشغّل الاختبارات هنا**. البناء وتشغيل الاختبارات في GitHub Actions بعد الرفع.
- **عتاد SAT>IP حقيقي**: لا يوجد. الاختبار الشامل يستخدم **خادم SAT>IP وهمياً** (RTSP + RTP على loopback) كما طلبت، ولا أدّعي نجاح أي اختبار على جهاز حقيقي.

لم أطلب منك اختباراً يدوياً في هذه المرحلة، ولم أوقف العمل بسبب غياب جهاز SAT>IP.

---

## 2. البنية — SAT>IP كمصدر بيانات فقط

SAT>IP أُضيف خلف `ITunerDevice` نفسها التي يستعملها BDA وNetwork-TS، فلا Pipeline موازٍ ولا Demultiplexer ثانٍ. تدفق البيانات:

```
SatIpTuner (RTP/UDP) → يُزيل ترويسة RTP → TsFramer (محاذاة 188 بايت)
   → ITunerDevice.Data → نفس خط المحرك: TsAligner/Scanner/Guide + PluginEngine (فك التشفير)
   → demux/PAT/PMT/PSI/PES/EPG/Picons/BISS/MD-API/Recording/Timeshift (دون أي تغيير)
```

- الضبط (تردد/استقطاب/معدل ترميز/FEC/تضمين/DVB-S/S2/multistream) يأتي من `TuneRequest` نفسه الذي تستخدمه البطاقة المحلية، ويُحوَّل إلى استعلام SAT>IP. لذا **الفحص (scan) يعمل كأي موالِف**: كل `Tune` = أمر `PLAY` جديد على نفس الجلسة.
- فك التشفير (BISS/MD-API/FFDecsa) وEPG وPicons والتسجيل وTimeshift كلها downstream ولم تُلمس، فتعمل تلقائياً على تدفق SAT>IP.

---

## 3. الملفات الجديدة والمعدّلة

| الملف | النوع | الدور |
|------|------|------|
| `src/NOVA.DVB/SatIpModels.cs` | جديد | `SatIpServer` (اسم/مضيف/منفذ/مُصنّع/موديل/UDN/عدد الموالفات/القدرات) و`SatIpTunerStatus` (قفل/مستوى/جودة). |
| `src/NOVA.DVB/SatIpDiscovery.cs` | جديد | اكتشاف SSDP/UPnP، تحليل وصف الجهاز XML، حساب عدد الموالفات من X_SATIPCAP، إضافة يدوية، فرز/دمج التكرار. |
| `src/NOVA.DVB/SatIpClient.cs` | جديد | عميل RTSP: `OPTIONS/SETUP/PLAY/TEARDOWN`، إدارة الجلسة والمهلة، وبنّاء استعلام SAT>IP من `TuneRequest`. |
| `src/NOVA.DVB/SatIpTuner.cs` | جديد | `ITunerDevice` لـ SAT>IP: ربط منفذي RTP/RTCP، SETUP+PLAY، إعادة الضبط بـ PLAY، استقبال RTP، حالة الإشارة من RTCP، keep-alive، عدّادات، TEARDOWN عند الإغلاق. |
| `src/NOVA.DVB/TsFramer.cs` | جديد | محاذاة TS إلى حزم 188 بايت (مشترك، ليس demux)؛ يُستخدم في SatIpTuner، ولم يُمَس NetworkTsTuner. |
| `src/NOVA.DVB/TunerManager.cs` | معدّل | فرع `SatIp => new SatIpTuner(settings.Url)` (سطر واحد؛ كان يرمي NotSupported). |
| `src/NOVA.DVB.Host/Program.cs` | معدّل | أمر `satipDiscover` → حدث `satipServers`؛ حمولة `satip` في `pollSignal` (حالة RTSP/جلسة/بايت/حزم/أخطاء/خمول). |
| `design/src/native.js` | معدّل | تفعيل بطاقة SAT>IP؛ لوحة الاكتشاف/القائمة/الإضافة اليدوية/مصدر DiSEqC/حالة RTSP وTS الحيّة؛ معالجات؛ حدث `satipServers`. |
| `design/src/i18n-mouad.js` | معدّل | سلاسل عربية لـ SAT>IP. |
| `src/NOVA.UI/wwwroot/index.html` | معدّل | إعادة البناء. |
| `tests/NOVA.Tests/SatIpTests.cs` | جديد | اختبارات: تحليل XML، بنّاء الاستعلام، حالة RTCP، تحليل URL، TsFramer، واختبار شامل بخادم RTSP وهمي. |

**لم يُمَس**: `BdaTuner.cs`، `ITunerDevice.cs`، `MockTuner.cs`، `NetworkTsTuner.cs`، `TunerConnectionSettings.cs`، وأي جزء من DirectShow/BDA.

---

## 4. الاكتشاف (SSDP/UPnP)

- بثّ `M-SEARCH` إلى `239.255.255.250:1900` بنوع `urn:ses-com:device:SatIPServer:1` (رشقتان لتعويض فقد UDP).
- لكل رد: قراءة `LOCATION`، جلب وصف الجهاز XML، واستخراج `friendlyName`، `manufacturer`، `modelName`، `UDN`، و`X_SATIPCAP` (مثل `DVBS2-4` → 4 موالفات).
- دمج التكرار عبر UDN/المضيف، فرز بالاسم، التعامل مع شبكة صامتة (إرجاع ما وُجد دون استثناء).
- إضافة خادم يدوياً من `host` أو `host:port` أو `rtsp://…`.
- اختفاء الخادم: كل بحث يعيد بناء القائمة من جديد، فالخوادم المختفية لا تبقى.

---

## 5. RTSP

عميل بسيط فوق TCP يلتزم بالتسلسل الفعلي: `SETUP` (نقل unicast RTP مع `client_port`) ← قراءة `Session;timeout` و`com.ses.streamID` و`server_port`، ثم `PLAY`. إعادة الضبط = `PLAY` باستعلام جديد على `stream=<id>`. `OPTIONS` دورية كـ keep-alive وفق مهلة الخادم. `TEARDOWN` عند الإغلاق. لا يُفترض دعم أي خاصية اختيارية: تُرسل فقط معاملات الضبط التي تحتاجها القناة، و«Auto» وقيم multistream غير المضبوطة تُحذف.

تحويل الضبط إلى معاملات SAT>IP: `src, freq, pol(h/v/l/r), msys(dvbs/dvbs2), sr, mtype(qpsk/8psk/…), fec(23,34,…), ro, plts, isi, pls, pids=all`. (`pids=all` لأن MouadDVB يُجري demux/فك تشفير كامل محلياً.)

---

## 6. استقبال TS

- RTP/UDP على زوج منافذ (RTP زوجي، RTCP فردي التالي).
- إزالة ترويسة RTP عبر `NetworkTsTuner.RtpPayloadStart` (معاد استخدامها، لا تكرار)، ثم `TsFramer` للمحاذاة على `0x47`، وحمل الحزم المقسّمة بين الحزم، ودعم 188 بايت.
- حالة الإشارة (قفل/مستوى/جودة) تُقرأ من حزم RTCP APP («SES1» تحمل `tuner=fe,level,lock,quality,…`).
- `Async I/O` + `CancellationToken` في كل الحلقات.
- ملاحظة صريحة: حزم **204 بايت** غير مدعومة حالياً لأن بقية المحرك يعمل على 188 بايت (كما هو الآن)؛ هذا قيد، لا خطأ.

---

## 7. إدارة الموالفات

- عدد الموالفات يُعرض من `X_SATIPCAP`.
- اختيار المدخل/القمر عبر معامل `src` (DiSEqC 1–4) في الواجهة.
- منع التعارض: `Open()` في المحرك يستدعي `Close()` أولاً فيُنهي الجلسة السابقة (`TEARDOWN` + تحرير المنافذ) قبل فتح جديدة، فلا تتكرر جلسات RTSP ولا تتعارض.
- تحرير الموالف عند الإغلاق: `Dispose` يرسل `TEARDOWN` بمهلة قصيرة ثم يغلق المنافذ ويوقف keep-alive.
- أكثر من جلسة: مدعوم ضمنياً لأن كل فتح جلسة مستقلة؛ وجلسة واحدة نشطة في المحرك في كل لحظة (نموذج موالِف واحد نشِط).

---

## 8. الواجهة

صفحة «مصدر الموالِف» وُسّعت: بطاقة SAT>IP صارت نشِطة، وعند اختيارها تظهر: زر «ابحث في الشبكة»، قائمة الخوادم المكتشَفة (الاسم/المضيف/المُصنّع/الموديل/عدد الموالفات)، إضافة خادم يدوياً، اختيار مصدر DiSEqC، زر اتصال/قطع، ولوحة حيّة: حالة RTSP، جلسة RTSP، استقبال TS، معدل البت، حزم TS، أخطاء الحزم. التردد/LNB يأتيان من القناة/الفحص (مكتوب بوضوح في الواجهة). واجهتا BDA وNetwork-TS لم تتغيّرا.

---

## 9. الأداء والاستقرار

- كل عمليات الشبكة async خارج خيط الواجهة؛ الاكتشاف في المحرك يعمل على Task منفصل ولا يحجب خيط الأوامر.
- إيقاف keep-alive والمهام والمنافذ عند الإغلاق؛ `Dispose` متكرّر وآمن.
- إعادة ضبط عبر PLAY على نفس الجلسة؛ تبديل المصادر يمرّ عبر `Close()` الذي يحرّر كل شيء.
- منع تكرار جلسات RTSP بقفل `SemaphoreSlim` حول الضبط وبإغلاق الجلسة السابقة.

---

## 10. نتائج البناء والاختبارات

- **JS/CSS**: بُني ونجح (`build.py`)، وفحص الصياغة للحزمة الكاملة ناجح.
- **C#**: لم يُبنَ هنا (لا .NET). الاختبارات الجديدة في `SatIpTests.cs`: تحليل وصف XML، عدّ الموالفات، الإضافة اليدوية، بنّاء استعلام SAT>IP (مع حذف Auto/multistream غير المضبوط)، تحليل حالة RTCP، تحليل URL، TsFramer، واختبار شامل مع خادم RTSP وهمي يستقبل TS فعلياً عبر loopback.

---

## 11. القيود المتبقية

- لم يُختبر على خادم SAT>IP حقيقي ولا على Windows/WebView2.
- حزم 204 بايت غير مدعومة (المحرك على 188).
- نقل RTP فقط (unicast)؛ لم يُنفَّذ RTP-over-TCP (interleaved) ولا RTSP over HTTP.
- حالة الإشارة تعتمد إرسال الخادم لـ RTCP؛ خادم لا يرسلها → تُعرض «يستقبل» من تدفق البيانات دون مستوى/جودة.
- التردد/LNB تُدار من القناة والخادم، لا من لوحة SAT>IP (قرار تصميمي مطابق لبنية MouadDVB).

---

## 12. الالتزام بالشروط

لم أعدّل BDA، ولم أكسر Network-TS، ولم أنشئ Pipeline أو Demultiplexer موازياً، ولم أحذف أي ميزة، ولم أبدأ Enigma2 أو المرحلة 4، ولم أطلب اختباراً يدوياً.

**أتوقّف هنا وأنتظر موافقتك قبل المرحلة 4 (Enigma2).**
