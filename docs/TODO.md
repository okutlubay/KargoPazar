# Yapılacaklar

Denetim raporu (Atakan & Co, Kasım 2026) sonrası ertelenen işler.

## Altyapı

- **Talep bildirimi e-postası:** Kod hazır (`backend/Services/Implementations/LeadNotifier.cs`), ama kapalı: `appsettings.json` içinde `Smtp.Username` boş olduğu için yalnızca log yazıyor. Açmak için `hello@kargopazar.com` posta kutusunun SMTP kullanıcı adı ve uygulama şifresini (ya da SES SMTP kimlik bilgilerini) `Smtp` bloğuna girin; `Smtp.Host` ve `Smtp.Port` değerlerini de sağlayıcıya göre değiştirin. O zamana kadar yeni talepleri veritabanındaki `leads` tablosundan takip edin.
- **DMARC'ı sıkılaştırma:** SPF, DKIM ve DMARC 28 Kasım 2026'da kuruldu, DMARC şimdilik `p=none`. Gelen raporlarda sorun yoksa 2–4 hafta sonra Route 53'te `_dmarc` kaydını `p=quarantine`, daha sonra `p=reject` yapın.
- **Google Search Console:** Alan adını DNS TXT kaydıyla doğrulayın ve `https://www.kargopazar.com/sitemap.xml` adresini gönderin. Dizine eklenme hatalarını ve arama görünürlüğünü buradan izleyin.
- **API alan adı:** API'yi `api.kargopazar.com` adresine taşıyın; CORS, CSP (`customHttp.yml`) ve `.env.production` değerlerini güncelleyin.

## Kod (sonra karar verilecek)

- **Panelde fiyatı sunucuda hesaplayın.** Landing tamam: 29 Kasım 2026'dan beri fiyatlar `POST /api/public/quote` ile sunucuda hesaplanıyor. Panelde ise iş mantığı hâlâ tarayıcıda çalışıyor (gönderi oluşturma ve cüzdandan düşme dahil). Tarife kartları (`rate_cards`, taşıyıcı maliyet tabloları) üç yoldan açık: `/app/` JS paketi (`shared/carriers.js` ve `rate_cards` seed parçası), giriş yapan her kullanıcıya giden `/api/state` yanıtı ve herkese açık demo girişi. Kapatmak için panelin fiyat, gönderi ve cüzdan işlemlerini sunucu uçlarına taşımak gerekiyor (büyük iş).
- SSG / prerender, anahtar kelime sayfaları, `/en/` + hreflang, blog.
- HS kodu aramasını sunucuya taşıyın (hs6 paketi 888 KB); yazı tiplerini kendi sunucumuzdan sunun.
- Panelde talepleri (`leads`) listeleyen bir yönetim ekranı ekleyin.
- Marka kılavuzu; AI bölümü metinlerini satıcı diliyle yeniden yazın; DDP gibi terimlere açıklama ekleyin; yazı ölçeğini sadeleştirin.
- Temizlik:
  - Kullanılmayan signup i18n anahtarlarını ve `loginDemo()` fonksiyonunu silin.
  - `docs/ACCEPTANCE.md` ve `docs/DEMO_SCRIPT.md` içindeki eski demo isimlerini güncelleyin.
  - `npm run seed` çalışınca `origin_points.json` dosyasının silinmesi hatasını düzeltin.

## Hukuk

- Beş yasal metni KVKK avukatına inceletin. Yurt dışı aktarım için standart sözleşmeyi imzalayıp Kurul'a bildirin. Veri İşleme Sözleşmesi'ndeki Amazon maddesini güncel Amazon Data Protection Policy ile karşılaştırın. VERBİS kaydı gerekip gerekmediğini kontrol edin.
