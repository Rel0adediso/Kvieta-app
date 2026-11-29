# Kvieta kullanım ve kurtarma rehberi

> Windows x64 için güncel sürüm **Kvieta v1.0.1**. Topluluk Setup’ı Authenticode imzası taşımaz. İndirdiğiniz dosyayı SHA-256 özetiyle doğrulayın.

## Kurulum ve güncelleme

1. Windows Installer sürümü 7.0.2 olan yükleyiciyi resmî yayın sayfasından indirin. [Kvieta v1.0.1](https://github.com/Rel0adediso/Kvieta-app/releases/tag/v1.0.1)
2. `Kvieta-Setup-<sürüm>.exe` dosyasını açın ve Türkçe ya da English seçin.
3. Temiz kurulumda sihirbaz kullanım biçimi, koruma seviyesi, cihaz adı, günlük süre, Windows başlangıcı ve masaüstü kısayolunu sorar.
4. Kvieta zaten kuruluysa kurucu doğrudan **Güncelle/Onar** ekranına gider. Daha yeni paket yükseltme yapar; aynı sürüm onarım sunar; eski paket downgrade'i engeller.
5. Yönetici izni yalnız Windows Installer işlemi gerektiğinde istenir. Kurulum başarısız olursa yeni ilk kullanım ayarları kaydedilmez.
6. Güncellemeden sonra yeni şifreli bağlantıyı kullanmak için mevcut yönetici telefonlarını yeniden eşleştirin.

Kvieta varsayılan olarak `C:\Program Files\Kvieta` altına kurulur. Kullanıcı ayarları ve geçmiş `%LOCALAPPDATA%\Kvieta`, korunan policy ile Guardian durumu `%ProgramData%\Kvieta` altında tutulur. Güncelleme ve onarım bu alanları korur.

- **V1’e ilk geçiş.** Yeni Setup’ı mevcut Alpha veya 7.0.0 önizleme kurulumunun üzerine çalıştırın ve güncelleme seçeneğini kullanın.
- **Masaüstü güncellemeleri.** Kvieta imzalı güncelleme bilgisini doğrular ve paketi arka planda hazırlar. Hazır paket sonraki normal açılışta kurulur. Kontrol merkezinde **Kvieta güncellendi!** ve **Neler yeni?** görünür.
- **Guardian güncellemeleri.** Kontrol merkezinde **Guardian güncellemesi var** bildirimi gösterilir. Bağlantıdan resmî yayın sayfasını açıp Setup’ı indirin ve kurulum sihirbazıyla güncelleyin.

## Arayüz ve hızlı rehber

Öğretici ilk Kontrol Merkezi açılışında otomatik görünür. Ekrandaki alanları işaretleyerek
Bugün, uygun modlarda Plan, Uygulamalar, Geçmiş ve Ayarlar sayfalarını sırayla tanıtır.
**Esc** veya sağ üstteki **Öğreticiyi atla** turu kapatır; **?** veya **F1** tekrar açar.
Kurulum sonrası telefon eşleştirmesini iptal edersen teklif sonraki açılışlarda tekrarlanmaz;
telefonunu daha sonra Ayarlar'dan bağlayabilirsin. Telefon bağlamak kurtarma kodlarını geçersizleştirmez.
**Ayarlar → Görünüm ve genel → Yazı ve arayüz boyutu** ile arayüzü %100, %110, %125 veya %150
ölçeğinde görüntüleyebilirsiniz. Tercih cihazda saklanır. **Ctrl + / Ctrl -** boyutu
değiştirir; **Ctrl 0** varsayılana döner. Sol menü de büyür; dar pencerelerde kartlar
alt alta geçer ve içerik dikey kaydırılır. Koruma, gizlilik ve bakım ayarları ayrı açılır başlıklardadır.

Plan saatlerini doğrudan 09:30 biçiminde yazabilir veya yanındaki okla seçebilirsiniz.
Uygulama eklerken birden fazla .exe seçebilirsiniz. Plan ve uygulama kurallarını
**Kaydet** ile uygulayın. Esnek kişisel modda kural değişiklikleri bekletilmez ve
**Ek süre iste** gösterilmez; haftalık plan için Dengeli veya Korumalı düzeyini seçin.

Geçmiş ekranında günlük kayıtlar öndedir; ek ölçümler **Ritim · eğilimler ve hedefler**
bölümündedir. **Koruma hizmetini başlat**, durmuş Windows Guardian hizmetini
çalıştırır. Odak oturumu başlatmak için Bugün ekranını kullanın.

## İlk kullanım biçimleri

- **Farkındalık:** Kısıtlama olmadan, yapılandırılan uygulamaların kullanımını cihazda ölçer.
- **Kişisel:** Plan ve limitleri kişinin kendi düzeni için uygular. Esnek kullanıcı kontrollüdür; Dengeli aktif zaman penceresinde oturum yüzeyini korur.
- **Aile:** Bir aile üyesinin ayrı bir Windows yöneticisince yönetilen standart hesabı içindir. Yönetici PIN'i ve Guardian ile kuralları korur.

Kişisel kullanımda **Hızlı odak**, Bugün ekranından veya tray menüsünden 25, 50 ya da 90 dakikalık oturum başlatır. Bugün ekranında özel süre seçilebilir ve yalnız ayrı bir yerel tercih dosyasında tutulan son odak süresi tekrarlanabilir. Odak hedefi günlük limiti veya izin verilen planı uzatmaz.

Bugün ekranı kalan süreyi, ölçülen kullanımı, düne göre değişimi ve sıradaki planı öne çıkarır.
En çok kullanılan uygulamalar **Uygulamalar** sayfasındadır; günlük kullanım uygulama adına göre
tarayıcılar, iletişim, üretkenlik, eğlence ve diğer uygulamalar olarak otomatik gruplanır.
Farkındalık modunda da kullanım kartları görülebilir; kural düzenleme sunulmaz.
Veri yoksa veya ilk günse uydurma karşılaştırma gösterilmez.

Ölçülen bir uygulamadaki **Kural oluştur** eylemi dosya seçici açmadan günlük limit, yalnız plan içinde kullanım, odakta engelleme, sınırsız kullanım veya kalıcı engel seçeneklerini sunar. Kullanım geçmişi tam dosya yolu yerine yalnız çalıştırılabilir dosya adını sakladığı için mevcut kuralı olmayan uygulama ilk kural oluşturulurken açık olmalıdır. Değişiklik **Kaydet** sonrasında ve Kişisel/Aile onay kurallarına uygun biçimde uygulanır.

Sürenin bitmesine 15, 5 ve 1 dakika kala oturum yüzeyi sakin bir toparlanma kartı sunar: işi kaydettiğini onaylama, kontrollü mola verme, kullanım biçimi izin veriyorsa ek süre isteme veya yarını planlamak için Kontrol Merkezi'ni açma.

**Ritim Serisi** her gün tek bir anlamlı sonucu ödüllendirir: Farkındalıkta günlük özeti inceleme, Kişisel · Esnek kullanımda bir odak oturumu tamamlama veya planlı Kişisel/Aile kullanımında günlük dengeyi koruma. Dinlenme günleri seriyi bozmaz ya da ilerletmez. Her yedi başarılı gün en fazla iki tane tutulabilen bir Ritim Koruyucu kazandırır; 3, 7, 14, 30, 50 ve 100 günlük kilometre taşları gösterilir. Yönetici onaylı geçici izin ve kurtarma günleri koruyucu tüketmez, seriyi bozmaz. Haftalık özet odak süresini ve en çok artan/azalan uygulama eğilimlerini içerir. İsteğe bağlı 1200×630 paylaşım kartı cihazda üretilir ve uygulama adı içermez. Öneri uygulanabilir, ertesi güne bırakılabilir veya bu cihazda kalıcı gizlenebilir.

Kurulum sırasında beş düzenlenebilir niyet şablonu yararlı bir başlangıç sunar: Kullanımımı gör, Odaklan, Oyun düzeni, Akşam bırak ve Aile düzeni. Şablon uygun kullanım biçimini seçer ve gerektiğinde kurulum tamamlanmadan değiştirilebilen haftalık planı doldurur.

Aile modunda yönetici, oturum aktifken veya moladayken mevcut PIN korumalı eylemle ek süre verebilir; günlük sürenin tamamen dolmasını beklemek gerekmez.

Haftalık planı, günlük limiti ve uygulama kurallarını gözden geçirip **Kaydet** düğmesine basın. Korumalı kullanımda yönetici PIN'i ile tek kullanımlık kurtarma kodlarını güvenli ve ayrı bir yerde saklayın.

## Uygulama davranışları

- **Kalıcı kapalı:** Tanınan uygulamayı ve ilişkili alt süreçleri çalışırken sonlandırır.
- **Süreli:** Günlük kullanımı sayar ve tanımlanan süre dolduğunda uygulamayı kapatır.
- **Serbest:** Engellemez; yerel ölçüm açıksa farkındalık için kullanım süresini gösterebilir.
- **Kaldır:** Yalnız uygulama kuralını siler; programı Windows'tan kaldırmaz.

### Kısa video koruması

Web Koruması ayarlarında **Dopamin Tuzağı Koruması (Shorts & Reels)** seçeneğini etkinleştirin. Desteklenen YouTube Shorts, Instagram Reels, Facebook Reels ve TikTok sayfalarında çalışır. Ayarı kaydedip açık tarayıcıları yeniden başlatın.

### Telefon eşleştirme ve Aile kuralları

Kontrol merkezindeki telefon bölümünden uyumlu bir Kvieta Mobil sürümünü eşleştirin. Onaylamadan önce istenen izinleri inceleyin. Yeni Aile ilkesi komutları güncel [yetkilendirme protokolünü](mobile-parent-policy-v1.md) gerektirir. Telefon bağlantısını aynı bölümden kaldırabilirsiniz.

## Sağlık ve Kurtarma Merkezi

Ayarlar altındaki sistem sağlığı bölümü uygulama, installer, Guardian ve yerel veri durumunu ayrı ayrı gösterir.

- **Saati onayla:** Yanlış saat uyarısını Windows yönetici onayıyla temizler; sistem saatini değiştirmez.
- **Ayarları geri yükle:** Son doğrulanmış ayar kopyasını geri getirir; kullanım geçmişini silmez.
- **Kurulumu onar:** Varsa saklanan kurulum kaynağını kullanır ve Windows yönetici onayı ister. Planları, PIN kaydını ve kullanım geçmişini korur.
- **Tanılama raporu:** PIN, kurtarma kodu, pencere başlığı ve içerik toplamayan bir JSON raporu dışa aktarır.

Guardian eksik veya sağlıksızsa onarımı Windows yöneticisi olarak onaylayın. Sorun sürerse hata kodunu not edip `%ProgramData%\Kvieta\SetupLogs` klasörünü kontrol edin. Hata bildirimi açmadan önce paylaşacağınız dosyaları inceleyin.

## Verilerim

Yerel veri kategorilerini, saklama süresini, tarih aralığını ve dışa aktarımda
uygulama adı bulunup bulunmadığını görmek için **Ayarlar > Gizlilik ve veri >
Verilerim** yolunu açın. JSON ve CSV dosyası yalnız hedefi siz seçtikten sonra
oluşturulur; mevcut dosyanın üzerine yazmak ayrıca onay ister. PIN, kurtarma kodu,
anahtar, odak niyeti ve tanılama dışa aktarıma eklenmez.

Silme üç açık kapsamdadır: sınırlı Ritim özetini koruyarak ayrıntılı kullanım,
ham kullanımı koruyarak yalnız Ritim Serisi/Koruyucular veya kullanım ve ritmin
tamamı. Her kapsam onay ister. Planlar, uygulama kuralları, PIN durumu, güvenlik
kimliği ve Guardian koruması bu işlemlerle kaldırılmaz.

Süre uyarıları, odak sonuçları, ritim kutlamaları ve öneriler önceliklendirilip
tekilleştirilir. Uyku/yeniden açılış sonrası süresi geçmiş mesajlar gösterilmez;
düşük öncelikli bildirimler PIN penceresinin odağını çalmaz. Gerekli güncel eylem
Bugün veya oturum yüzeyinde bulunmaya devam eder.

## Kaldırma

Kvieta'yı kaldırmak için uygulamada **Ayarlar > Uygulamayı kaldır** yolunu kullanın veya Windows **Yüklü uygulamalar** listesinden Kvieta'yı seçin. Windows Installer yönetici onayı isteyebilir.

Kaldırma, yeniden kurulum veya yükseltme sırasında yerel ayarların ve geçmişin korunması amaçlanır. Verileri de silmek isterseniz önce gerekli dışa aktarımı alın; alpha sürümünde veri temizliğini ayrıca ve dikkatle yapın.

## Bilinen sınırlar

- Protected kullanım, ayrı yönetici hesabıyla yönetilen standart Windows kullanıcısı için tasarlanır; Windows yöneticisine veya fiziksel disk erişimine karşı mutlak koruma değildir.
- Çoklu monitör, farklı DPI, uyku/hibernation ve tam installer yaşam döngüsü final V1 matrisi henüz tamamlanmadı.
- Alpha test installer'ı imzasız olduğu için Windows SmartScreen uyarı gösterebilir.

Güvenlik sınırları için [SECURITY.tr.md](SECURITY.tr.md), yardım ve bildirim yolu için [Destek](../.github/SUPPORT.md) belgesine bakın.
