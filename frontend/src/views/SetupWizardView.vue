<template>
  <main v-if="bootstrapState !== 'ready'" class="setup-shell">
    <section class="auth-card">
      <p v-if="bootstrapState === 'loading'" role="status">{{ t("panel.common.loading") }}</p>
      <SectionLoadError v-else :message="banner" @retry="initializeView" />
    </section>
  </main>
  <main v-else-if="mode !== 'dashboard'" class="setup-shell">
    <section class="auth-card">
      <!--
        GİRİŞ EKRANI MARKASI: burada gösterilen HER ZAMAN sunucu geneli (yöneticinin) markasıdır.
        Bayi bazlı marka giriş ekranında GÖSTERİLEMEZ: kullanıcı henüz kimliğini kanıtlamadığı
        için hangi bayiye ait olduğu bilinmez. Adres/alan adından tahmin etmek ise kimlik
        doğrulanmadan "bu sunucuda şu bayi var" bilgisini herkese açardı. Plesk'in davranışı da
        budur (merkezî giriş sayfası bayi bazında markalanmaz).
      -->
      <div v-if="brandLogo || brandName" class="auth-brand">
        <img v-if="brandLogo" class="auth-logo" :src="brandLogo" :alt="brandName" />
        <span class="auth-brand-name">{{ brandName }}</span>
      </div>

      <div class="auth-copy">
        <span class="status-line"></span>
        <p class="meta">{{ t("panel.layout.subtitle") }}</p>
        <h1>{{ heading }}</h1>
        <p class="lead">{{ subtitle }}</p>
      </div>

      <!-- GİRİŞ EKRANI HATA ŞERİDİ: role olmadan ekran okuyucu yanlış parolayı hiç duymuyordu. -->
      <p v-if="banner" :class="['notice', { error: bannerError }]" :role="bannerError ? 'alert' : 'status'">
        {{ banner }}
      </p>

      <section v-if="mode === 'setup' && installing" class="setup-progress">
        <h3>{{ installProgress?.failed ? t("panel.setup.progress.failedTitle") : installProgress?.completed ? t("panel.setup.progress.doneTitle") : t("panel.setup.progress.title") }}</h3>
        <p class="meta">{{ t("panel.setup.progress.hint") }}</p>
        <ul class="progress-steps">
          <li v-for="(step, index) in installProgress?.steps ?? []" :key="index" :class="['progress-step', step.status]">
            <span class="step-icon" aria-hidden="true">
              <span v-if="step.status === 'running'" class="step-spinner"></span>
              <span v-else-if="step.status === 'done'">✓</span>
              <span v-else>✕</span>
            </span>
            <!-- ADIMIN SEBEBİ GÖSTERİLİR. Sunucu her tamamlanan adımla birlikte bir `detail`
                 gönderiyor ve başarısız adımlarda oraya kurulum hatasının GERÇEK metnini yazıyor
                 (bkz. ComponentBootstrapper: FormatInstallError). Arayüz bu alanı hiç basmıyordu:
                 kullanıcı bir ✕ görüyor, neden olduğunu hiçbir yerde göremiyordu. Alan doluysa
                 yazılır; boşsa hiçbir şey iddia edilmez. -->
            <span class="step-text">
              <span class="step-name">{{ setupStepLabel(step.name) }}</span>
              <small v-if="step.detail">{{ step.detail }}</small>
            </span>
          </li>
          <li v-if="(installProgress?.steps?.length ?? 0) === 0" class="progress-step">
            <span class="step-icon"><span class="step-spinner"></span></span>
            <span class="step-text"><span class="step-name">{{ t("panel.setup.progress.preparing") }}</span></span>
          </li>
        </ul>

        <!-- KISMİ BAŞARISIZLIK ÖZETİ. Bileşen kurucusu tek bir bileşende takıldığında kalanlara
             devam eder, yani işlem "tamamlandı" olarak biter ama listede ✕'ler kalır. Önceden
             bunun tek izi listedeki simgeydi ve sayfa 1,2 saniye sonra kendini panele
             yönlendiriyordu; kullanıcı eksik kurulanı okuyamadan ekranı kaybediyordu. -->
        <p v-if="installProgress?.completed && failedSteps.length" class="notice warn-banner" role="alert">
          <strong>{{ t("panel.setup.progress.partialTitle") }}</strong>
          <span>{{ t("panel.setup.progress.partialBody", { count: failedSteps.length }) }}</span>
        </p>
        <p v-else-if="installProgress?.completed" class="notice" role="status">{{ t("panel.setup.progress.redirecting") }}</p>

        <template v-if="installProgress?.failed">
          <p class="notice error" role="alert">{{ installProgress?.error }}</p>
          <p class="meta">{{ t("panel.setup.progress.failedHint") }}</p>
        </template>

        <!-- Sonuç ne olursa olsun kullanıcının ÖNÜ AÇIK: kurulum yarım kaldığında panel yine
             kurulmuştur (yönetici hesabı oluşturuldu), eksik bileşenler Mağaza'dan kurulabilir.
             Yönlendirme artık otomatik değil çünkü hata mesajının okunması gerekiyor. -->
        <div v-if="installConnectionFailures" class="notice error" role="alert">
          <p>{{ t(installPolling ? "panel.setup.progress.reconnecting" : "panel.setup.progress.connectionLost") }}</p>
          <p v-if="installLastChecked" class="meta">{{ t("panel.setup.progress.lastChecked", { time: installLastChecked }) }}</p>
          <button v-if="!installPolling" type="button" class="secondary" @click="pollInstallProgress">{{ t("panel.setup.progress.retryConnection") }}</button>
        </div>
        <div v-if="installHalted" class="row-actions">
          <button type="button" class="form-submit" @click="continueAfterInstall">
            {{ t("panel.setup.progress.continue") }}
          </button>
        </div>
      </section>

      <!--
        KURULUM FORMU — İKİ ADLANDIRILMIŞ GRUP.
        Sekiz alan tek bir yığın hâlinde diziliydi: "onay parolası"nın hemen ardından "güvenli
        giriş yolu", onun ardından dil ve port geliyordu. Alanların hepsi aynı görünüyor ve
        aralarında bir sınır yok; kullanıcının ürünle ilk karşılaşması bu ekran olduğu için
        "burada ne isteniyor" sorusunun cevabı BAŞLIKLA veriliyor. Hiçbir alan kaldırılmadı,
        sırası da değişmedi — yalnızca ait oldukları grubun adı yazıldı.
      -->
      <form v-if="mode === 'setup' && !installing" class="form-grid setup-form" @submit.prevent="submitSetup">
        <p class="form-group-label">{{ t("panel.setup.groupAdmin") }}</p>
        <label>
          <span>{{ t("panel.form.adminUserName") }}</span>
          <input v-model="setupForm.userName" minlength="3" maxlength="32" required />
        </label>
        <label>
          <span>{{ t("panel.form.email") }}</span>
          <input v-model="setupForm.email" type="email" required />
        </label>
        <label>
          <span>{{ t("panel.form.password") }}</span>
          <PasswordField v-model="setupForm.password" minlength="12" required />
        </label>
        <label>
          <span>{{ t("panel.form.confirmPassword") }}</span>
          <PasswordField v-model="setupForm.confirmPassword" minlength="12" required />
        </label>

        <p class="form-group-label">{{ t("panel.setup.groupPanel") }}</p>
        <label>
          <span>{{ t("panel.form.securePath") }}</span>
          <input v-model="setupForm.secureEntryPath" pattern="^[a-z0-9]+(?:-[a-z0-9]+)*$" required />
        </label>
        <label>
          <span>{{ t("panel.form.language") }}</span>
          <select v-model="setupForm.preferredLanguage">
            <option value="tr">{{ t("panel.language.tr") }}</option>
            <option value="en">{{ t("panel.language.en") }}</option>
          </select>
        </label>
        <label>
          <span>{{ t("panel.form.port") }}</span>
          <input v-model.number="setupForm.preferredHttpsPort" type="number" min="1" max="65535" required readonly aria-readonly="true" />
          <span class="meta">{{ t("panel.settings.httpsPortFixed", { port: setupForm.preferredHttpsPort }) }}</span>
        </label>
        <label class="checkbox">
          <input v-model="setupForm.installRecommendedComponents" type="checkbox" />
          <span>{{ t("panel.setup.installRecommended") }}</span>
        </label>

        <button type="submit" class="form-submit" :disabled="setupStore.loading">
          {{ t("panel.setup.submit") }}
        </button>
      </form>

      <!--
        GİRİŞ / PAROLA formları TEK SÜTUN.
        `.form-grid` panelin genel form ızgarasıdır ve base.css'te ÜÇ sütundur; giriş kartı da onu
        kullandığı için "Kullanıcı adı", "Parola" ve "Beni hatırla" 720px'lik kartta yan yana üç
        hücreye bölünüyor, altındaki iki düğme de kendi hücrelerine dağılıyordu. Bir giriş formu
        okuma yönü tek olan kısa bir dizidir; üç sütun burada bilgi değil kalabalık üretiyordu.
      -->
      <form v-else-if="authView === 'login'" class="form-grid auth-form" @submit.prevent="submitLogin">
        <label>
          <span>{{ t("panel.auth.userNameOrEmail") }}</span>
          <input v-model="loginForm.userNameOrEmail" required />
        </label>
        <label>
          <span>{{ t("panel.form.password") }}</span>
          <!-- minlength BİLEREK YOK: giriş formu parola KURMAZ, doğrular. 12 karakter kuralı yalnız parola
               KURULAN yerlerde (kurulum, sıfırlama, değiştirme) geçerli; burada koyunca eski/kısa parolalı
               kullanıcı tarayıcı doğrulamasına takılıp neden giriş yapamadığını anlamıyordu. -->
          <PasswordField v-model="loginForm.password" required />
        </label>
        <label v-if="requiresTwoFactor">
          <span>{{ t("panel.auth.twoFactorCode") }}</span>
          <input v-model="loginForm.twoFactorCode" maxlength="14" autocomplete="one-time-code" required />
          <small class="field-hint">{{ t("panel.auth.twoFactorRecoveryHint") }}</small>
        </label>
        <label class="checkbox">
          <input v-model="loginForm.rememberMe" type="checkbox" />
          <span>{{ t("panel.auth.rememberMe") }}</span>
        </label>

        <button type="submit" class="form-submit" :disabled="authStore.loading">
          {{ requiresTwoFactor ? t("panel.auth.verify") : t("panel.auth.login") }}
        </button>
        <!-- ÜÇÜNCÜL EYLEM: "Şifremi unuttum" bir kaçış yoludur, giriş yapmakla YARIŞMAZ.
             `.link-button` sınıfı burada kullanılıyordu ama tanımı YALNIZCA FilesView'in kapsamlı
             (scoped) stilinde var; kapsamlı CSS bileşenler arası geçmediği için bu düğme hiçbir
             stil almıyor, `secondary` + kartın `button { width: 100% }` kuralıyla birincil düğmeyle
             AYNI BOYDA, tam genişlikte ikinci bir düğme olarak çiziliyordu. Giriş ekranında iki
             eşit ağırlıkta düğme, gözün nereye gideceğini söylemez. Sınıf burada tanımlandı ve
             `secondary` düştü: metin bağlantısı olması gereken şey metin bağlantısı oldu. -->
        <button type="button" class="link-button" @click="authView = 'forgot'">
          {{ t("panel.auth.forgotPassword") }}
        </button>
      </form>

      <form v-else-if="authView === 'forgot'" class="form-grid auth-form" @submit.prevent="submitForgotPassword">
        <p class="lead">{{ t("panel.auth.forgotHint") }}</p>
        <label>
          <span>{{ t("panel.form.email") }}</span>
          <input v-model="forgotForm.email" type="email" required />
        </label>
        <button type="submit" class="form-submit" :disabled="authStore.loading">{{ t("panel.auth.forgotSubmit") }}</button>
        <button type="button" class="link-button" @click="authView = 'login'">
          {{ t("panel.auth.backToLogin") }}
        </button>
      </form>

      <form v-else-if="authView === 'reset'" class="form-grid auth-form" @submit.prevent="submitResetPassword">
        <p class="lead">{{ t("panel.auth.resetHint") }}</p>
        <label>
          <span>{{ t("panel.auth.newPassword") }}</span>
          <PasswordField v-model="resetForm.newPassword" minlength="12" required />
        </label>
        <label>
          <span>{{ t("panel.auth.newPasswordConfirm") }}</span>
          <PasswordField v-model="resetForm.confirmPassword" minlength="12" required />
        </label>
        <button type="submit" class="form-submit" :disabled="authStore.loading">{{ t("panel.auth.resetSubmit") }}</button>
        <button type="button" class="link-button" @click="authView = 'login'">
          {{ t("panel.auth.backToLogin") }}
        </button>
      </form>
    </section>
  </main>

  <MainLayout
    v-else
    :sections="dashboardSections"
    :active-section="activeSection"
    :title="activeSectionMeta.label"
    :description="activeSectionMeta.description"
    :subtitle="t('panel.layout.subtitle')"
    :panel-name="brandName"
    :logo-url="branding.logoDataUrl"
    :logo-link-url="branding.logoLinkUrl"
    :machine-name="systemStore.overview?.machineName || t('panel.common.notAvailable')"
    :secure-entry-path="currentSecurePath"
    :user-name="authStore.session?.user?.userName || '-'"
    :user-email="authStore.session?.user?.email || '-'"
    :role="authStore.session?.user?.role || '-'"
    :panel-version="systemStore.overview?.panelVersion || '-'"
    :is-two-factor-enabled="authStore.session?.user?.isTwoFactorEnabled ?? false"
    :resolved-theme="resolvedThemeMode"
    :attention-summary="attentionSummary"
    :attention-loading="attentionLoading"
    :attention-error="attentionError"
    :attention-open="attentionOpen"
    @navigate="handleNavigation"
    @open-site="openSiteFromSearch"
    @open-mail-domain="openMailDomainFromSearch"
    @refresh="refreshDashboard"
    @toggle-theme="toggleTheme"
    @logout="logout"
    @attention-toggle="toggleAttention"
    @attention-close="attentionOpen = false"
    @attention-refresh="loadAttention(false)">
    <template #banner>
      <div class="banner-stack">
        <!--
          ASKI ŞERİDİ (P0): askıdaki abonelikte sunucu bütün yazma isteklerini
          `403 subscription.suspended_readonly` ile reddediyor. Bu şerit olmadan kullanıcı her
          düğmede kırmızı hata görür ve sebebini ancak hatayı okursa anlar. Sebep ADIYLA yazılır;
          "askıda" tek kelimesi "ne yapmam gerekiyor" sorusunu cevaplamıyordu.
        -->
        <p v-if="subscriptionStore.isSuspended" class="notice error suspended-banner" role="alert">
          <strong>{{ t("panel.subscription.suspendedBannerTitle") }}</strong>
          <span>{{ t(`panel.subscription.reason.${subscriptionStore.suspendReason}`) }}</span>
        </p>
        <!-- Bulundugunuz sayfaya ait dikkat maddeleri. Tek yerden beslenir; hedef sayfalarin
             hicbirine ayri ayri eklemek gerekmez. Madde yoksa hicbir sey gorunmez. -->
        <AttentionSectionNotice
          :items="attentionItemsFor(activeSection)"
          @refresh="loadAttention(false)"
          @open="attentionOpen = true" />
        <p v-if="showDefaultPortWarning" class="notice warn-banner" role="status">
          {{ t("panel.dashboard.defaultPortWarning") }}
        </p>
        <!--
          İŞLEM SONUCU EKRANA SABİTLENİR (`page-notice`, bkz. styles/base.css).
          Bu şerit kabuğun en üstünde, akış içinde çiziliyordu: uzun bir sayfanın altında
          "Kaydet"e basan kullanıcı sonucu HİÇ görmüyor, işlemin geçtiğini bilmediği için ikinci
          kez basıyordu. Bu yuva UsersView ve AccountView'ın `notify` bildirimlerini de taşıdığı
          için düzeltme o iki ekranı da kapsar.
          Yığındaki DİĞER şeritler (askı, dikkat, port uyarısı) akışta kalır: onlar bir işlemin
          sonucu değil, sayfanın kalıcı durumudur.
        -->
        <p v-if="banner" :class="['notice', 'page-notice', { error: bannerError }]" :role="bannerError ? 'alert' : 'status'">
          {{ banner }}
        </p>
      </div>
    </template>

    <!-- Rolün menüsünde olmayan bir bölüme adres çubuğundan (?section=monitor) gelinirse, eskiden sessizce
         Ana Sayfa'ya atılıyor ya da (menüde olmayan ama şablonda rol denetimi bulunmayan bölümlerde) boş
         ekran çiziliyordu. Artık sebebi söylenir; kural menüyle AYNI listeden (dashboardSections) gelir. -->
    <section v-if="deniedSection" class="panel module-shell section-denied" role="alert">
      <h2>{{ t("panel.auth.sectionDeniedTitle") }}</h2>
      <p class="meta">{{ t("panel.auth.sectionDeniedBody") }}</p>
      <button class="secondary compact" @click="leaveDeniedSection">{{ t("panel.navigation.home") }}</button>
    </section>

    <DashboardOverviewView
      v-else-if="activeSection === 'home'"
      :overview="systemStore.overview"
      :overview-confirmed="systemStore.overviewConfirmed"
      :overview-error="systemStore.overviewError"
      @retry-overview="systemStore.fetchOverview().catch(() => {})"
      :loading="systemStore.loading"
      :sites-count="sitesCount"
      :total-binding-count="totalBindingCount"
      :ftp-user-count="ftpUserCount"
      :can-read-ftp-count="canReadFtpCount"
      :database-count="databaseCount"
      :security-status-label="securityStatusLabel"
      :secure-path="currentSecurePath"
      :audit-items="authStore.auditLogs"
      :allowed-sections="dashboardSections.map((section) => section.id)"
      :panel-update="panelUpdate"
      :panel-update-error="panelUpdateLoad.message.value"
      :attention="attentionSummary"
      @navigate="handleNavigation"
      @retry-panel-update="loadPanelUpdate" />

    <WebsiteWorkspaceView
      v-else-if="activeSection === 'sites' && (isAdmin || isReseller || isCustomer)"
      :open-request="siteOpenRequest" />

    <SiteBuilderView v-else-if="activeSection === 'sitebuilder'" />

    <FtpView v-else-if="activeSection === 'ftp' && (isAdmin || isReseller || isCustomer)" />

    <DatabasesView v-else-if="activeSection === 'database' && isAdmin" />

    <MyDatabasesView v-else-if="activeSection === 'database' && (isReseller || isCustomer)" />

    <MailView
      v-else-if="activeSection === 'mail' && (isAdmin || isCustomer || isReseller)"
      :key="mailDomainFromSearch"
      :domain="mailDomainFromSearch" />

    <MonitoringView
      v-else-if="activeSection === 'monitor'"
      :overview="systemStore.overview"
      :overview-confirmed="systemStore.overviewConfirmed"
      :overview-error="systemStore.overviewError"
      @retry-overview="systemStore.fetchOverview().catch(() => {})"
      :loading="systemStore.loading" />

    <SecurityView v-else-if="activeSection === 'security' && isAdmin" />
    <!-- Denetim kayıtları HER role açık: uç kapsamı kendisi uyguluyor (AuditVisibility), müşteri
         kendi aboneliğini, bayi kendi müşterilerini, yönetici sunucu genelini görür. Ekranı yalnız
         yöneticiye göstermek, kiracının kendi hesabında ne olduğunu göremediği anlamına gelirdi. -->
    <AuditLogsView v-else-if="activeSection === 'audit'" />

    <BillingView v-else-if="activeSection === 'billing' && isAdmin" />

    <FilesView v-else-if="activeSection === 'files' && (isAdmin || isCustomer || isReseller)" />

    <!-- Yedek bölümü müşteride VE bayide: BackupController `Reseller` rolüne izin veriyor
         (kapsam EnsureSiteAsync ile kendi müşterilerinin siteleriyle sınırlı). Menüde yoktu,
         yani bayi kendi müşterisinin yedeğini alamıyordu. -->
    <BackupView v-else-if="activeSection === 'backup' && (isCustomer || isReseller)" />

    <CronView v-else-if="activeSection === 'tasks' && (isAdmin || isReseller || isCustomer)" />

    <SubUsersView v-else-if="activeSection === 'subusers' && isCustomer && !isSubUser" />

    <!-- Hesap yönetimi (Müşteriler & Bayiler) ve "Hesabım" artık ayrı ekranlar. -->
    <UsersView v-else-if="activeSection === 'accounts' && (isAdmin || isReseller)" @notify="showBanner" />

    <AccountView v-else-if="activeSection === 'account'" @notify="showBanner" />
    <AiConnectionView v-else-if="activeSection === 'ai'" />

    <ServerToolsView v-else-if="activeSection === 'tools' && isAdmin" />

    <MigrationView v-else-if="activeSection === 'migration' && isAdmin" />

    <ClusterView v-else-if="activeSection === 'cluster' && isAdmin" />

    <SoftwareView v-else-if="activeSection === 'software' && isAdmin" />

    <AdvisorView v-else-if="activeSection === 'advisor' && isAdmin" @navigate="handleNavigation" />

    <SeoView v-else-if="activeSection === 'seo'" />

    <!-- Bayi de bu bölüme girer ama YALNIZ "Marka" sekmesini görür: sunucu ayarları (güvenlik,
         bildirim, güncelleme, lisans) hem sekme hem de uç düzeyinde yöneticiye kilitli kalır. -->
    <section v-else-if="activeSection === 'settings' && (isAdmin || isReseller)" class="panel module-shell settings-workspace">
      <div class="module-head">
        <div>
          <h2>{{ t("panel.settings.title") }}</h2>
          <p class="meta">{{ t("panel.settings.subtitle") }}</p>
        </div>
        <span :class="['status-pill', securityStatusLabel === t('panel.status.enabled') ? 'ok' : 'warn']">
          {{ securityStatusLabel }}
        </span>
      </div>

      <div class="module-toolbar">
        <div class="segmented-tabs settings-tabs" role="tablist">
          <button role="tab" :aria-selected="settingsTab === 'general'" v-if="isAdmin" :class="{ active: settingsTab === 'general' }" @click="settingsTab = 'general'">
            {{ t("panel.settings.tab.general") }}
          </button>
          <!-- Marka sekmesi bayide de var: bayi kendi markasını kendisi yönetir (Plesk modeli). -->
          <button role="tab" :aria-selected="settingsTab === 'branding'" :class="{ active: settingsTab === 'branding' }" @click="openBrandingTab">
            {{ t("panel.branding.tab") }}
          </button>
          <button role="tab" :aria-selected="settingsTab === 'security'" v-if="isAdmin" :class="{ active: settingsTab === 'security' }" @click="settingsTab = 'security'">
            {{ t("panel.settings.tab.security") }}
          </button>
          <button role="tab" :aria-selected="settingsTab === 'errorReports'" v-if="isAdmin" :class="{ active: settingsTab === 'errorReports' }" @click="settingsTab = 'errorReports'">
            {{ t("panel.settings.tab.errorReports") }}
          </button>
          <button role="tab" :aria-selected="settingsTab === 'notifications'" v-if="isAdmin" :class="{ active: settingsTab === 'notifications' }" @click="settingsTab = 'notifications'">
            {{ t("panel.settings.tab.notifications") }}
          </button>
          <button role="tab" :aria-selected="settingsTab === 'updates'" v-if="isAdmin" :class="{ active: settingsTab === 'updates' }" @click="settingsTab = 'updates'">
            {{ t("panel.settings.tab.updates") }}
          </button>
          <!-- Lisans YALNIZ yöneticide (uç de `Administrator`). Lisanslama kapalı kurulumlarda
               sekme yine görünür ama içerik "kapalı" bilgi kutusundan ibaret olur: kullanıcı
               "acaba lisans ekranı var mı" diye panelde aramasın. -->
          <button role="tab" :aria-selected="settingsTab === 'license'" v-if="isAdmin" :class="{ active: settingsTab === 'license' }" @click="settingsTab = 'license'">
            {{ t("panel.license.title") }}
          </button>
        </div>
        <div class="settings-account">
          <strong>{{ authStore.session?.user?.userName }}</strong>
          <span>{{ authStore.session?.user?.email }}</span>
        </div>
      </div>

      <section v-if="settingsTab === 'general' && isAdmin" class="form-surface settings-section">
        <div class="section-head">
          <div>
            <h3>{{ t("panel.settings.generalTitle") }}</h3>
            <p class="meta">{{ t("panel.settings.generalHint") }}</p>
          </div>
          <span v-if="panelPreferences.restartRequired" class="status-pill warn">{{ t("panel.settings.restartRequired") }}</span>
        </div>

        <!-- Tercihler gelmeden alanlar varsayılan değerleriyle doluydu; kaydedilirse gerçek
             ayarların üzerine yazılıyordu. -->
        <p v-if="!panelPreferencesLoaded" class="empty-state" role="status" aria-live="polite">
          {{ t("panel.common.loading") }}
        </p>

        <template v-else>
        <div class="form-grid">
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.panelName") }}</span>
            <input v-model="panelPreferences.panelName" maxlength="64" />
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.form.language") }}</span>
            <select v-model="panelPreferences.defaultLanguage">
              <option value="tr">{{ t("panel.language.tr") }}</option>
              <option value="en">{{ t("panel.language.en") }}</option>
            </select>
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.themeMode") }}</span>
            <select v-model="panelPreferences.themeMode">
              <option value="dark">{{ t("panel.settings.theme.dark") }}</option>
              <option value="light">{{ t("panel.settings.theme.light") }}</option>
              <option value="system">{{ t("panel.settings.theme.system") }}</option>
            </select>
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.uiDensity") }}</span>
            <select v-model="panelPreferences.uiDensity">
              <option value="compact">{{ t("panel.settings.density.compact") }}</option>
              <option value="comfortable">{{ t("panel.settings.density.comfortable") }}</option>
            </select>
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.serverAddress") }}</span>
            <input v-model="panelPreferences.serverAddress" />
            <small class="field-hint">{{ t("panel.settings.dnsSync.autoHint") }}</small>
            <!-- Adres ayarlanmadığında sunucu makinenin İÇ IP'sini yazıyor (192.168.x.x gibi) ve
                 müşteriye e-posta ile giden bağlantılar o adresi taşıyor: müşteri açamıyor, panel
                 "gönderildi" diyordu. Uyarı ENGELLEMEZ — iç ağa kurulmuş panelde adres doğrudur.
                 `=== false` bilerek: alan sunucudan gelmemişse (eski istemci/eksik yanıt) uyarı
                 gösterilmez, çünkü o durumda uyarının doğru olduğunu bilmiyoruz. -->
            <small
              v-if="panelPreferences.serverAddressExternallyReachable === false"
              class="field-hint warn-text"
            >{{ t("panel.settings.serverAddressNotPublic") }}</small>
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.defaultSiteRoot") }}</span>
            <input v-model="panelPreferences.defaultSiteRoot" />
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.defaultBackupRoot") }}</span>
            <input v-model="panelPreferences.defaultBackupRoot" />
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.form.port") }}</span>
            <input v-model.number="panelPreferences.preferredHttpsPort" type="number" min="1" max="65535" readonly aria-readonly="true" />
            <span class="meta" data-testid="https-port-fixed">{{ t("panel.settings.httpsPortFixed", { port: panelPreferences.preferredHttpsPort }) }}</span>
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.lockoutMinutes") }}</span>
            <input v-model.number="panelPreferences.loginLockoutMinutes" type="number" min="1" max="1440" />
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.settings.defaultRuntimeProfile") }}</span>
            <select v-model="panelPreferences.defaultRuntimeProfile">
              <option value="auto">{{ t("panel.sites.runtime.auto") }}</option>
              <option value="static">{{ t("panel.sites.runtime.static") }}</option>
              <option value="php">{{ t("panel.sites.runtime.php") }}</option>
              <option value="aspnet">{{ t("panel.sites.runtime.aspnet") }}</option>
              <option value="classic-asp">{{ t("panel.sites.runtime.classicAsp") }}</option>
              <option value="mixed">{{ t("panel.sites.runtime.mixed") }}</option>
              <option value="node">{{ t("panel.sites.runtime.node") }}</option>
              <option value="python">{{ t("panel.sites.runtime.python") }}</option>
            </select>
          </label>
          <label class="check-field settings-check">
            <input v-model="panelPreferences.allowHttpFallback" type="checkbox" />
            <span>{{ t("panel.settings.allowHttpFallback") }}</span>
          </label>
          <label class="check-field settings-check">
            <input v-model="panelPreferences.installRuntimeIfMissing" type="checkbox" />
            <span>{{ t("panel.settings.installRuntimeIfMissing") }}</span>
          </label>
        </div>
        <div class="row-actions">
          <button class="compact" :disabled="preferencesBusy" @click="savePanelPreferences">{{ t("panel.settings.saveGeneral") }}</button>
        </div>
        <ServerAddressDnsSyncCard :result="panelPreferences.serverAddressDnsSync" :current-address="savedServerAddress" :busy="preferencesBusy" :feedback-version="dnsSyncFeedbackVersion" @retry="retryServerAddressDns" />

        <!-- Panel erişimi: paneli yöneticinin KENDİ alan adıyla ve geçerli sertifikayla dışarıya
             açar. Yapay zeka istemcileri kendinden imzalı sertifikayı kabul etmiyor, bu yüzden
             MCP bağlantısının ön koşulu. -->
        <PanelAccessCard />
        <InstallationReportingCard />
        </template>
      </section>

      <!-- ÖZEL MARKA (white-label). Yönetici sunucu markasını, bayi kendi markasını düzenler;
           hangi kapsama yazıldığı isteğin GÖVDESİNDEN değil oturumdan belirlenir (BrandingController). -->
      <section v-else-if="settingsTab === 'branding'" class="form-surface settings-section">
        <div class="section-head">
          <div>
            <h3>{{ t("panel.branding.title") }}</h3>
            <p class="meta">{{ isReseller ? t("panel.branding.resellerHint") : t("panel.branding.serverHint") }}</p>
          </div>
          <span class="status-pill">{{ isReseller ? t("panel.branding.scopeReseller") : t("panel.branding.scopeServer") }}</span>
        </div>

        <p v-if="!brandingLoaded" class="empty-state" role="status" aria-live="polite">
          {{ t("panel.common.loading") }}
        </p>

        <template v-else>
          <div class="form-grid">
            <label class="stacked-field">
              <span class="field-label">{{ t("panel.branding.panelName") }}</span>
              <input v-model="brandingForm.panelName" maxlength="64" :placeholder="panelPreferences.panelName" />
              <small class="field-hint">{{ t("panel.branding.panelNameHint") }}</small>
            </label>
            <label class="stacked-field">
              <span class="field-label">{{ t("panel.branding.accent") }}</span>
              <!-- #2563eb BİLEREK sabit: bu bir STİL değil, beyaz etiket marka renginin
                   VARSAYILAN DEĞERİ (kullanıcının düzenlediği veri). Panel belirtecine
                   bağlanırsa marka rengi kendi kendini takip eder ve varsayılan anlamsızlaşır. -->
              <span class="accent-row">
                <input v-model="brandingForm.accentColor" maxlength="7" placeholder="#2563eb" />
                <input
                  class="accent-swatch"
                  type="color"
                  :value="brandingForm.accentColor || '#2563eb'"
                  :title="t('panel.branding.accent')"
                  @input="pickAccentColor" />
              </span>
              <small class="field-hint">{{ t("panel.branding.accentHint") }}</small>
            </label>
            <label class="stacked-field">
              <span class="field-label">{{ t("panel.branding.logoLink") }}</span>
              <input v-model="brandingForm.logoLinkUrl" maxlength="255" placeholder="https://" />
              <small class="field-hint">{{ t("panel.branding.logoLinkHint") }}</small>
            </label>
          </div>
          <div class="row-actions">
            <button class="compact" :disabled="brandingBusy" @click="saveBranding">{{ t("panel.branding.save") }}</button>
          </div>

          <!--
            GÖRSELLER SEÇİLİR SEÇİLMEZ yüklenir (ayrı bir "kaydet" yok): dosya seçmek zaten bir
            onaydır ve iki adımlı akışta kullanıcı, seçtiği logonun kaydedilmediğini ancak sayfayı
            yenileyince fark ederdi. Kabul kararı SUNUCUDA, dosyanın İÇERİĞİNE bakılarak verilir;
            buradaki `accept` yalnızca dosya seçicinin varsayılan süzgecidir, bir güvenlik denetimi
            DEĞİLDİR.
          -->
          <div class="brand-assets">
            <div class="brand-asset">
              <span class="field-label">{{ t("panel.branding.logo") }}</span>
              <div class="brand-asset-preview">
                <img v-if="brandingForm.logoDataUrl" :src="brandingForm.logoDataUrl" :alt="t('panel.branding.logo')" />
                <span v-else class="meta">{{ t("panel.branding.none") }}</span>
              </div>
              <input
                type="file"
                accept="image/png,image/jpeg,image/gif,image/webp"
                :disabled="brandingBusy" @change="uploadBrandingAsset('logo', $event)" />
              <button
                type="button"
                class="secondary compact"
                :disabled="brandingBusy || !brandingForm.logoDataUrl"
                @click="removeBrandingAsset('logo')">
                {{ t("panel.branding.remove") }}
              </button>
              <small class="field-hint">{{ t("panel.branding.logoHint") }}</small>
            </div>

            <div class="brand-asset">
              <span class="field-label">{{ t("panel.branding.favicon") }}</span>
              <div class="brand-asset-preview">
                <img v-if="brandingForm.faviconDataUrl" :src="brandingForm.faviconDataUrl" :alt="t('panel.branding.favicon')" />
                <span v-else class="meta">{{ t("panel.branding.none") }}</span>
              </div>
              <input
                type="file"
                accept="image/png,image/x-icon,image/vnd.microsoft.icon,.ico"
                :disabled="brandingBusy" @change="uploadBrandingAsset('favicon', $event)" />
              <button
                type="button"
                class="secondary compact"
                :disabled="brandingBusy || !brandingForm.faviconDataUrl"
                @click="removeBrandingAsset('favicon')">
                {{ t("panel.branding.remove") }}
              </button>
              <small class="field-hint">{{ t("panel.branding.faviconHint") }}</small>
            </div>
          </div>
        </template>
      </section>

      <section v-else-if="settingsTab === 'security' && isAdmin" class="form-surface settings-section">
        <div class="section-head">
          <div>
            <h3>{{ t("panel.security.title") }}</h3>
            <p class="meta">{{ t("panel.settings.securityHint") }}</p>
          </div>
        </div>
        <div class="form-grid two">
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.form.securePath") }}</span>
            <input v-model="securityForm.secureEntryPath" pattern="^[a-z0-9]+(?:-[a-z0-9]+)*$" />
          </label>
          <label class="stacked-field">
            <span class="field-label">{{ t("panel.security.allowedIps") }}</span>
            <textarea v-model="securityForm.allowedIpAddressesText" rows="4" :placeholder="t('panel.security.allowedIpsPlaceholder')"></textarea>
            <span v-if="callerIpAddress" class="meta" data-testid="security-caller-ip">
              {{ t("panel.security.callerIp", { ip: callerIpAddress }) }}
              <button v-if="!callerIpListed" type="button" class="compact" data-testid="security-add-caller-ip" @click="addCallerIpToList">{{ t("panel.security.addCallerIp") }}</button>
            </span>
            <span v-if="authStore.securitySettings?.storedListCorrupt" class="notice error" role="alert" data-testid="security-list-corrupt">{{ t("panel.security.storedListCorrupt") }}</span>
            <span class="meta">{{ t("panel.security.callerIpWarning") }}</span>
            <span v-if="hasLoopbackEntry" class="notice error" role="alert" data-testid="security-loopback-warning">{{ t("panel.security.loopbackWarning") }}</span>
          </label>
        </div>
        <div class="row-actions">
          <button class="compact" @click="saveSecuritySettings">{{ t("panel.security.save") }}</button>
        </div>
      </section>

      <NotificationsView v-else-if="settingsTab === 'notifications' && isAdmin" />
      <ErrorReportsView v-else-if="settingsTab === 'errorReports' && isAdmin" />
      <UpdateView v-else-if="settingsTab === 'updates' && isAdmin" />
      <LicenseView v-else-if="settingsTab === 'license' && isAdmin" />
    </section>
  </MainLayout>
</template>

<script setup lang="ts">
import { getFormattingLocale } from '../utils/locale';
import { abortableDelay, pollProgress } from "../utils/progressPolling";
import { safeRelativePath } from "../utils/url";
import { closeConfirmDialog } from "../components/ConfirmDialog.vue";
import { closePromptDialog } from "../components/PromptDialog.vue";
import router from "../router";
import { allowNavigation } from "../composables/navigationGuard";
import { setPanelLocale } from "../i18n";
import { resetAllStores } from "../stores/resetAll";
import { computed, onBeforeUnmount, onMounted, reactive, ref, watch } from "vue";
import SectionLoadError from "../components/SectionLoadError.vue";
import { useI18n } from "vue-i18n";
import PasswordField from "../components/PasswordField.vue";
import MainLayout from "../layouts/MainLayout.vue";
import { useBrandingWorkspace } from "../composables/useBrandingWorkspace";
import { getMailWorkspace } from "../api/mail";
import { getSessionEpoch, readSecureEntryPath, setSessionExpiredHandler } from "../api/client";
import { getFtpUsers } from "../api/ftp";
import { getMyDatabases } from "../api/myDatabases";
import {
  emptyBranding,
  getPanelPreferences,
  updatePanelPreferences,
  syncServerAddressDns,
  type Branding,
  type PanelPreferences
} from "../api/panelSettings";
import { useAppsStore } from "../stores/apps";
import { extractApiDetails, extractApiMessage, useAuthStore } from "../stores/auth";
import { useDatabasesStore } from "../stores/databases";
import { usePhpStore } from "../stores/php";
import { useProxyStore } from "../stores/proxy";
import { useSetupStore, type OperationProgress } from "../stores/setup";
import { useSitesStore } from "../stores/sites";
import { useSoftwareStore } from "../stores/software";
import { useSubscriptionStore } from "../stores/subscription";
import { useSystemStore } from "../stores/system";
import AttentionSectionNotice from "../components/AttentionSectionNotice.vue";
import PanelAccessCard from "../components/PanelAccessCard.vue";
import InstallationReportingCard from "../components/InstallationReportingCard.vue";
import ServerAddressDnsSyncCard from "../components/ServerAddressDnsSyncCard.vue";
import { dnsSyncHasFailure, usePanelPreferencesMutation } from "../composables/usePanelPreferencesMutation";
import DashboardOverviewView from "./DashboardOverviewView.vue";
import { checkForUpdate, type UpdateStatus } from "../api/update";
import { useSectionError } from "../composables/useNotice";
import { useAttentionSummary } from "../composables/useAttentionSummary";
import { lazyView } from "../utils/lazyView";

/*
 * BÖLÜMLER TALEP ÜZERİNE İNDİRİLİR (bkz. utils/lazyView.ts).
 *
 * Bu kabuk bölüm görünümlerini statik import ediyordu: giriş ekranını görmek için bile tüm
 * panelin kodu (tek parça 1,1 MB) indiriliyordu. Artık her bölüm kendi paketinde ve yalnız
 * açıldığında iner.
 *
 * DashboardOverviewView BİLEREK statik: her girişte açılan ilk ekran o; onu da ayırmak her
 * oturum açılışına bir gidiş-dönüş ve bir "Yükleniyor…" titremesi eklerdi.
 */
const AuditLogsView = lazyView(() => import("./AuditLogsView.vue"));
const BillingView = lazyView(() => import("./BillingView.vue"));
const CronView = lazyView(() => import("./CronView.vue"));
const DatabasesView = lazyView(() => import("./DatabasesView.vue"));
const MigrationView = lazyView(() => import("./MigrationView.vue"));
const ClusterView = lazyView(() => import("./ClusterView.vue"));
const MyDatabasesView = lazyView(() => import("./MyDatabasesView.vue"));
const AdvisorView = lazyView(() => import("./AdvisorView.vue"));
const SeoView = lazyView(() => import("./SeoView.vue"));
const FilesView = lazyView(() => import("./FilesView.vue"));
const MailView = lazyView(() => import("./MailView.vue"));
const FtpView = lazyView(() => import("./FtpView.vue"));
const MonitoringView = lazyView(() => import("./MonitoringView.vue"));
const NotificationsView = lazyView(() => import("./NotificationsView.vue"));
const SecurityView = lazyView(() => import("./SecurityView.vue"));
const ServerToolsView = lazyView(() => import("./ServerToolsView.vue"));
const BackupView = lazyView(() => import("./BackupView.vue"));
const SubUsersView = lazyView(() => import("./SubUsersView.vue"));
const UsersView = lazyView(() => import("./UsersView.vue"));
const AccountView = lazyView(() => import("./AccountView.vue"));
const AiConnectionView = lazyView(() => import("./AiConnectionView.vue"));
const ErrorReportsView = lazyView(() => import("./ErrorReportsView.vue"));
const LicenseView = lazyView(() => import("./LicenseView.vue"));
const SoftwareView = lazyView(() => import("./SoftwareView.vue"));
const UpdateView = lazyView(() => import("./UpdateView.vue"));
const WebsiteWorkspaceView = lazyView(() => import("./WebsiteWorkspaceView.vue"));
const SiteBuilderView = lazyView(() => import("./SiteBuilderView.vue"));

type ViewMode = "setup" | "auth" | "dashboard";
type SectionItem = {
  id: string;
  label: string;
  description: string;
  glyph: string;
  badge?: string;
  /** Rozetin üzerine gelince görünen açıklama: eksikleri ADIYLA sayar. */
  badgeTitle?: string;
};
// Hesap yönetimi ("accounts" → UsersView) ve "Hesabım" ("account" → AccountView) artık ayrı bölümler;
// Ayarlar yalnızca yönetici kapsamındaki sunucu/panel ayarlarını barındırır.
type SettingsTab = "general" | "branding" | "security" | "notifications" | "errorReports" | "updates" | "license";

const i18n = useI18n();
// params: "{count} tane daha" gibi sayi iceren metinler icin. Verilmezse davranis aynidir.
const t = (key: string, params?: Record<string, unknown>) => {
  try {
    const value = params ? i18n.t(key, params) : i18n.t(key);
    if (typeof value !== "string") {
      console.error("Unexpected i18n value", key, value);
      return key;
    }

    return value;
  } catch (error) {
    console.error("Failed i18n key", key, error);
    return key;
  }
};
const setupStore = useSetupStore();
const authStore = useAuthStore();
const appsStore = useAppsStore();
const proxyStore = useProxyStore();
const softwareStore = useSoftwareStore();
const systemStore = useSystemStore();
const sitesStore = useSitesStore();
const phpStore = usePhpStore();
const databasesStore = useDatabasesStore();
const subscriptionStore = useSubscriptionStore();

const mode = ref<ViewMode>("setup");
const bootstrapState = ref<"loading" | "failed" | "ready">("loading");
const installing = ref(false);
const installProgress = ref<OperationProgress | null>(null);
const setupSecurePath = ref("");
const authView = ref<"login" | "forgot" | "reset">("login");
const forgotForm = reactive({ email: "" });
const resetForm = reactive({ token: "", newPassword: "", confirmPassword: "" });
const banner = ref("");
const bannerError = ref(false);
const requiresTwoFactor = ref(false);
const settingsTab = ref<SettingsTab>("general");
const activeSection = ref("home");
// Adresle istenen ama rolün menüsünde OLMAYAN bölüm ("yetkisiz" ekranı bunu gösterir).
const deniedSection = ref("");
// Panelin tanıdığı TÜM bölüm kimlikleri: "yetkisiz" ile "hiç böyle bir bölüm yok"u ayırır.
const KNOWN_SECTION_IDS = new Set([
  "home", "sites", "accounts", "sitebuilder", "mail", "ftp", "files", "database", "monitor", "seo", "advisor",
  "software", "tasks", "security", "audit", "billing", "tools", "migration", "cluster", "ai", "account",
  "settings", "backup", "subusers"
]);
function leaveDeniedSection() {
  deniedSection.value = "";
  activeSection.value = "home";
  void router.replace({ query: { section: "home" } });
}
let navigationReady = false;
function restorePanelLocation() {
  const query = router.currentRoute.value.query;
  const section = typeof query.section === "string" ? query.section : activeSection.value;
  const allowed = dashboardSections.value.some((item) => item.id === section);
  if (!allowed && section !== "home" && KNOWN_SECTION_IDS.has(section)) {
    deniedSection.value = section;
  } else if (section !== "home") {
    // Gerçekten başka (yetkili) bir bölüme gidildi. "home" burada KASITLI olarak ayrı: yetkisiz bölümden
    // adresi Ana Sayfa'ya çevirmemiz (aşağıdaki replace) kendi yankısı olarak tekrar buraya düşer ve
    // açıklama ekranını daha çizilmeden silerdi.
    deniedSection.value = "";
  }
  activeSection.value = allowed ? section : "home";
  if (activeSection.value === "settings") {
    const tabs = isAdmin.value ? ["general", "branding", "security", "errorReports", "notifications", "updates", "license"] : ["branding"];
    settingsTab.value = (tabs.includes(String(query.tab)) ? query.tab : tabs[0]) as SettingsTab;
    if (settingsTab.value === "branding" && !brandingLoaded.value) void loadBrandingSettings();
  }
  navigationReady = true;
  if (query.section !== activeSection.value) void router.replace({ query: { section: activeSection.value } });
}
watch(() => router.currentRoute.value, () => {
  if (navigationReady && mode.value === "dashboard") restorePanelLocation();
});
watch([activeSection, settingsTab], ([section, tab]) => {
  if (!navigationReady || mode.value !== "dashboard") return;
  const query = router.currentRoute.value.query;
  if (query.section !== section) void router.push({ query: { section, ...(section === "settings" ? { tab } : {}) } });
  else if (section === "settings" && query.tab !== tab) void router.push({ query: { ...query, tab } });
});
// Ana sayfa "yeni sürüm" bandı için panel güncelleme durumu (yalnızca admin doldurur).
const panelUpdate = ref<UpdateStatus | null>(null);
// Denetim yapılamadıysa bunu SÖYLERİZ; sessizlik "güncel" gibi okunuyordu.
const panelUpdateLoad = useSectionError();
const measuredFtpCount = ref<number | null>(null);
const measuredDatabaseCount = ref<number | null>(null);
const measuredMailCount = ref<number | null>(null);
const measuredAccountCount = ref<number | null>(null);
const measuredSites = ref(false);
let dashboardRead = 0;
let dashboardActive = true;
// "Dikkat" toplayıcısı (menü rozetleri + üst bar çekmecesi). Yalnız admin doldurur (uç admin-only).
const attention = useAttentionSummary(resolveApiMessage);
const { summary: attentionSummary, loading: attentionLoading, error: attentionError } = attention;
const attentionOpen = ref(false);
let refreshHandle: number | null = null;
let attentionHandle: number | null = null;

const setupForm = reactive({
  userName: "admin",
  email: "",
  password: "",
  confirmPassword: "",
  secureEntryPath: "panel",
  preferredLanguage: "tr",
  preferredHttpsPort: 8888,
  installRecommendedComponents: true
});

const loginForm = reactive({
  userNameOrEmail: "admin",
  password: "",
  twoFactorCode: "",
  rememberMe: true
});

const securityForm = reactive({
  secureEntryPath: "",
  allowedIpAddressesText: ""
});

const panelPreferences = reactive<PanelPreferences>({
  panelName: "AdaPanel",
  defaultLanguage: "tr",
  themeMode: "light",
  uiDensity: "compact",
  defaultSiteRoot: "C:\\inetpub\\wwwroot",
  defaultBackupRoot: "%ProgramData%\\AdaPanel\\backups",
  serverAddress: "",
  serverAddressDnsSync: null,
  preferredHttpsPort: 8888,
  // Sunucudan gelmeden önceki YER TUTUCU değer KAPALI olmalı: tercihler yüklenemeden form
  // kaydedilirse (istek hata verdi, kullanıcı hızlı davrandı) açık bir yer tutucu, oturum
  // çerezinin Secure bayrağını düşürüp paneli HTTP'ye açardı. Sunucu tarafındaki iki DTO'nun
  // başlangıç değeri de aynı sebeple kapalı.
  allowHttpFallback: false,
  loginLockoutMinutes: 15,
  defaultRuntimeProfile: "auto",
  installRuntimeIfMissing: true,
  restartRequired: false
});
// Tercihler sunucudan gelmeden yukarıdaki varsayılanlar gerçek ayar sanılıyordu (anahtarlar
// yanlış konumda görünüp yanlışlıkla üzerine kaydedilebiliyordu).
const panelPreferencesLoaded = ref(false);
const savedServerAddress = ref("");
const dnsSyncFeedbackVersion = ref(0);
let savedPanelPreferences: PanelPreferences | null = null;
const initialPanelPreferences = { ...panelPreferences };

/*
 * ÖZEL MARKA (white-label).
 *
 * İKİ AYRI DURUM, bilerek:
 *  - `branding`     : oturum açanın GÖRDÜĞÜ marka (giriş ekranı + panel kabuğu). Bayinin
 *                     müşterisi burada BAYİNİN markasını görür.
 *  - `brandingForm` : düzenlenen KENDİ kaydı (yöneticide sunucu, bayide bayinin kendisi).
 * İkisini tek nesnede tutmak, bayinin kendi formunu düzenlerken müşterisinin gördüğü değeri
 * değiştirdiğini sanmasına ya da tam tersine yol açardı.
 */
const branding = ref<Branding>(emptyBranding());
const brandingWorkspace = useBrandingWorkspace({
  active: () => dashboardActive,
  actor: dashboardActorKey,
  allowed: () => authStore.session?.isAuthenticated === true && (isAdmin.value || isReseller.value),
  apply: brand => applyBranding(brand, false),
  notify: showBanner,
  error: resolveApiMessage,
  saved: () => t("panel.branding.saved"),
  refreshFailed: () => t("panel.branding.savedRefreshFailed")
});
const { form: brandingForm, loaded: brandingLoaded, busy: brandingBusy, loadEffective: loadBranding,
  loadSettings: loadBrandingSettings, save: saveBranding, upload: uploadBrandingAsset,
  remove: removeBrandingAsset } = brandingWorkspace;

const isAdmin = computed(() => authStore.session?.user?.role === "Administrator");
const isCustomer = computed(() => authStore.session?.user?.role === "Customer");
const isReseller = computed(() => authStore.session?.user?.role === "Reseller");
// Abonelik altı ek kullanıcı (Plesk "additional user"): menü izin listesine göre daraltılır,
// "Kullanıcılar" bölümü gizlenir. Asıl dayatma backend'de (RequireSubUserSection).
const isSubUser = computed(() => authStore.session?.isSubUser === true);
const subUserAllowedSections = computed(() => authStore.session?.allowedSections ?? null);

function dashboardActorKey() {
  const session = authStore.session;
  return JSON.stringify([getSessionEpoch(), session?.isAuthenticated, session?.user?.id, session?.user?.role,
    session?.isSubUser, session?.allowedSections?.map(section => section.toLowerCase()).sort() ?? null]);
}
watch(dashboardActorKey, () => {
  if (!dashboardActive) return;
  brandingWorkspace.invalidate();
  brandingLoaded.value = false;
  brandingForm.value = emptyBranding();
  applyBranding(emptyBranding(), false);
  void loadBranding();
});
function canReadDashboardSection(section: string) {
  if (!authStore.session?.isAuthenticated || !(isAdmin.value || isCustomer.value || isReseller.value)) return false;
  return !isSubUser.value || !subUserAllowedSections.value ||
    subUserAllowedSections.value.some(item => item.toLowerCase() === section);
}
const canReadFtpCount = computed(() => (isAdmin.value || isReseller.value || isCustomer.value) && canReadDashboardSection("sites"));
const ftpUserCount = computed(() => canReadFtpCount.value ? measuredFtpCount.value : null);
const databaseCount = computed(() => canReadDashboardSection("database") ? measuredDatabaseCount.value : null);
const mailAccountCount = computed(() => canReadDashboardSection("mail") ? measuredMailCount.value : null);
const managedAccountCount = computed(() => (isAdmin.value || isReseller.value) ? measuredAccountCount.value : null);
const sitesCount = computed(() => canReadDashboardSection("sites") && measuredSites.value && sitesStore.loaded ? sitesStore.sites.length : null);
const totalBindingCount = computed(() => sitesCount.value === null ? null :
  sitesStore.sites.reduce((sum, site) => sum + site.bindings.length, 0));
function resetDashboardCounts() {
  dashboardRead++;
  measuredFtpCount.value = null;
  measuredDatabaseCount.value = null;
  measuredMailCount.value = null;
  measuredAccountCount.value = null;
  measuredSites.value = false;
}
watch(dashboardActorKey, resetDashboardCounts, { flush: "sync" });

const installedSoftwareCount = computed(() => softwareStore.catalog?.installed.length ?? 0);
const currentSecurePath = computed(() => securityForm.secureEntryPath || readSecureEntryPath() || setupForm.secureEntryPath);
const showDefaultPortWarning = computed(() => setupForm.preferredHttpsPort === 8888);
const securityStatusLabel = computed(() => {
  const twoFactorEnabled = authStore.session?.user?.isTwoFactorEnabled ?? false;
  const hasIpRestrictions = authStore.securitySettings?.hasIpRestrictions ?? securityForm.allowedIpAddressesText.trim().length > 0;
  return twoFactorEnabled && hasIpRestrictions
    ? t("panel.status.enabled")
    : (twoFactorEnabled || hasIpRestrictions ? t("panel.status.active") : t("panel.status.disabled"));
});

const heading = computed(() => mode.value === "setup" ? t("panel.setup.title") : t("panel.auth.title"));
const subtitle = computed(() => mode.value === "setup" ? t("panel.setup.subtitle") : t("panel.auth.subtitle"));

// Backend "dns" / "health" / "updates" gibi mantıksal bölümler döndürür; bunların üst menüde
// birebir karşılığı yok (DNS site araçlarında, servis sağlığı Sunucu Araçları'nda, güncellemeler
// Ayarlar > Güncellemeler sekmesinde). Rozet ve gezinme aynı eşlemeyi kullanır.
const ATTENTION_SECTION_ALIASES: Record<string, string> = {
  dns: "sites",
  health: "tools",
  updates: "settings"
};

// Bölüm başına dikkat sayısı (takma adlar katlanmış hâlde).
const attentionCounts = computed<Record<string, number>>(() => {
  const counts: Record<string, number> = {};
  for (const [section, count] of Object.entries(attentionSummary.value?.sectionCounts ?? {})) {
    const target = ATTENTION_SECTION_ALIASES[section] ?? section;
    counts[target] = (counts[target] ?? 0) + count;
  }

  return counts;
});

function attentionBadge(sectionId: string): string | undefined {
  const count = attentionCounts.value[sectionId] ?? 0;
  return count > 0 ? String(count) : undefined;
}

/**
 * Bir bölüme ait dikkat maddeleri (takma adlar katlanmış hâlde).
 *
 * Rozet şimdiye kadar yalnız SectionCounts okuyordu, yani öğelerin kendisi arayüze hiç
 * ulaşmıyordu; kullanıcı "3" görüyor ama neyin eksik olduğunu ancak tıklayıp arayarak
 * öğrenebiliyordu.
 */
function attentionItemsFor(sectionId: string) {
  return (attentionSummary.value?.items ?? []).filter(
    (item) => (ATTENTION_SECTION_ALIASES[item.section] ?? item.section) === sectionId
  );
}

/** Rozetin üzerine gelince görünecek metin: maddeleri ADIYLA sayar. */
function attentionBadgeTitle(sectionId: string): string | undefined {
  const items = attentionItemsFor(sectionId);
  if (items.length === 0) {
    return undefined;
  }

  // En fazla üç ad; gerisi "ve N tane daha" olarak özetlenir ki ipucu okunabilir kalsin.
  const names = items.slice(0, 3).map((item) => t(item.titleKey));
  const kalan = items.length - names.length;

  return kalan > 0
    ? `${names.join(" · ")} — ${t("panel.attention.badgeMore", { count: kalan })}`
    : names.join(" · ");
}

/**
 * Kiracı menüsüne "Yedekler" bölümünü ekler (Dosyalar'dan hemen sonra, yoksa sondan bir önceye).
 *
 * TEK KAYNAK: müşteri ve bayi aynı ekranı görür (`BackupController` her ikisine de açık, kapsamı
 * kendi sitelerine kilitli). İki yere elle kopyalandığında bayi dalı unutulmuştu.
 */
function injectBackupSection(list: SectionItem[]) {
  const filesIndex = list.findIndex((section) => section.id === "files");
  list.splice(filesIndex >= 0 ? filesIndex + 1 : Math.max(list.length - 1, 0), 0, {
    id: "backup",
    label: t("panel.navigation.backup"),
    description: t("panel.backup.subtitle"),
    glyph: "YD"
  });
}

const dashboardSections = computed<SectionItem[]>(() => {
  const sections: SectionItem[] = [
    // panel sırası: Web Siteleri → Posta → Dosyalar → Veritabanları → İstatistikler →
    // Uygulamalar/Mağaza → Zamanlanmış Görevler → Güvenlik → Araçlar/Ayarlar.
    { id: "home", label: t("panel.navigation.home"), description: t("panel.dashboard.subtitle"), glyph: "HM" },
    { id: "sites", label: t("panel.navigation.sites"), description: t("panel.sites.workspaceSubtitle"), glyph: "WS", badge: sitesStore.sites.length ? String(sitesStore.sites.length) : undefined },
    // Plesk gibi üst-düzey "Müşteriler & Bayiler" girişi (admin) / "Müşteriler" (bayi):
    // hesap yönetimi ekranı (UsersView) — kullanıcılar, planlar, kotalar, alt kullanıcılar.
    { id: "accounts", label: isReseller.value ? t("panel.navigation.customers") : t("panel.navigation.accounts"), description: t("panel.navigation.accountsDesc"), glyph: "MU", badge: managedAccountCount.value === null ? undefined : String(managedAccountCount.value) },
    { id: "sitebuilder", label: t("panel.navigation.siteBuilder"), description: t("panel.siteBuilder.subtitle"), glyph: "SK" },
    { id: "mail", label: t("panel.navigation.mail"), description: t("panel.mail.subtitle"), glyph: "ML", badge: mailAccountCount.value === null ? undefined : String(mailAccountCount.value) },
    { id: "ftp", label: t("panel.ftp.title"), description: t("panel.ftp.subtitle"), glyph: "FP", badge: ftpUserCount.value === null ? undefined : String(ftpUserCount.value) },
    { id: "files", label: t("panel.navigation.files"), description: t("panel.files.subtitle"), glyph: "FL" },
    { id: "database", label: t("panel.navigation.database"), description: t("panel.database.subtitle"), glyph: "DB", badge: databaseCount.value === null ? undefined : String(databaseCount.value) },
    { id: "monitor", label: t("panel.navigation.monitor"), description: t("panel.monitor.subtitle"), glyph: "MN", badgeTitle: attentionBadgeTitle("monitor"), badge: attentionBadge("monitor") },
    // Danışman rozeti = bekleyen dikkat maddesi sayısı; Mağaza rozeti = bekleyen güncelleme
    // sayısı (yoksa eskisi gibi kurulu bileşen sayısı).
    { id: "seo", label: t("panel.navigation.seo"), description: t("panel.seo.subtitle"), glyph: "SE" },
    { id: "advisor", label: t("panel.navigation.advisor"), description: t("panel.advisor.subtitle"), glyph: "AD", badgeTitle: attentionBadgeTitle("advisor"), badge: attentionBadge("advisor") },
    { id: "software", label: t("panel.navigation.store"), description: t("panel.software.subtitle"), glyph: "ST", badgeTitle: attentionBadgeTitle("software"), badge: attentionBadge("software") ?? (installedSoftwareCount.value ? String(installedSoftwareCount.value) : undefined) },
    { id: "tasks", label: t("panel.navigation.tasks"), description: t("panel.tasks.subtitle"), glyph: "TK" },
    { id: "security", label: t("panel.navigation.security"), description: t("panel.security.subtitle"), glyph: "SC", badgeTitle: attentionBadgeTitle("security"), badge: attentionBadge("security") },
    { id: "audit", label: t("panel.navigation.audit"), description: t("panel.audit.subtitleAdmin"), glyph: "DK" },
    { id: "billing", label: t("panel.navigation.billing"), description: t("panel.billing.subtitle"), glyph: "FT" },
    { id: "tools", label: t("panel.navigation.serverTools"), description: t("panel.serverTools.subtitle"), glyph: "AR", badgeTitle: attentionBadgeTitle("tools"), badge: attentionBadge("tools") },
    { id: "migration", label: t("panel.navigation.migration"), description: t("panel.migration.subtitle"), glyph: "MG" },
    // Çoklu sunucu (Plesk Multi Server karşılığı). Bu diziye eklenmesi TEK BAŞINA yönetici-only
    // demektir: bayi/müşteri/operatör dalları aşağıda AÇIK LİSTEYLE süzer, bu kimlik listede yok.
    { id: "cluster", label: t("panel.navigation.cluster"), description: t("panel.cluster.subtitle"), glyph: "SU" },
    // "Hesabım": oturum açan kullanıcının kendi profili (2FA, kurtarma kodları) — her rolde açık.
    // Yapay zeka baglantisi HER role acik: anahtarin yetkisi sahibinin rolunden turer, yani
    // musteri anahtari musterinin gordugu kadarini gorur. (Plesk yalniz yoneticiye izin veriyor.)
    { id: "ai", label: t("panel.navigation.aiConnection"), description: t("panel.aiConnection.subtitle"), glyph: "YZ" },
    { id: "account", label: t("panel.settings.tab.account"), description: t("panel.account.title"), glyph: "HS" },
    { id: "settings", label: t("panel.navigation.settings"), description: t("panel.settings.subtitle"), glyph: "AY", badgeTitle: attentionBadgeTitle("settings"), badge: attentionBadge("settings") },
    { id: "exit", label: t("panel.navigation.exit"), description: t("panel.auth.logout"), glyph: "EX" }
  ];

  if (isReseller.value) {
    // Bayi: kendi müşterilerini yönetir ("Müşteriler" ekranı) + müşterilerinin tüm site
    // kaynakları (Web Siteleri hub'ı: PHP/SSL/DNS/FTP/Proxy/WP/Stats/Backup/Hosting — hepsi
    // sahip-kapsamına göre EnsureSiteAsync ile filtreli; server-level araçlar hub'da gizli).
    // "Ayarlar" bayide artık GÖRÜNÜR ama tek sekmesi MARKA'dır: bayinin kendi müşterilerine
    // gösterdiği logo/ad/renk buradan yönetilir (Plesk'te de bayi kendi markasını kendisi kurar).
    // Sunucu ayarları — güvenlik, bildirim, güncelleme, lisans — hem sekme hem uç düzeyinde
    // yöneticiye kilitli kalır.
    const resellerSections = sections.filter((section) =>
      section.id === "home" ||
      section.id === "sites" ||
      section.id === "sitebuilder" ||
      section.id === "accounts" ||
      section.id === "mail" ||
      section.id === "ftp" ||
      section.id === "files" ||
      section.id === "database" ||
      section.id === "tasks" ||
      section.id === "audit" ||
      section.id === "ai" ||
      section.id === "account" ||
      section.id === "settings" ||
      section.id === "exit");

    // Yedek bölümü bayide de olmalı: BackupController `Reseller` rolüne izin veriyor ama menüde
    // yoktu, yani bayi kendi müşterisinin yedeğini panelden hiç alamıyordu.
    injectBackupSection(resellerSections);

    if (!resellerSections.some((section) => section.id === activeSection.value)) {
      activeSection.value = "home";
    }

    return resellerSections;
  }

  if (isCustomer.value) {
    // Müşteri KENDİ sitelerini + veritabanlarını yönetir (site/DB oluşturma kotaya tabi, kapsamı kendi sitelerine kilitli).
    let customerSections = sections.filter((section) =>
      section.id === "home" ||
      section.id === "sites" ||
      section.id === "sitebuilder" ||
      section.id === "mail" ||
      section.id === "ftp" ||
      section.id === "database" ||
      section.id === "files" ||
      section.id === "tasks" ||
      section.id === "audit" ||
      section.id === "ai" ||
      section.id === "account" ||
      section.id === "exit");
    // Kiracıya özel yedek bölümü (kendi kapsamındaki sitelerin yedekleri) — Dosyalar'dan sonra.
    injectBackupSection(customerSections);

    if (isSubUser.value) {
      // Alt-kullanıcı: izin listesi doluysa menü ona göre daraltılır (home/account/exit hep açık).
      const allowed = subUserAllowedSections.value;
      if (allowed) {
        const allowedSet = new Set(allowed.map((section) => section.toLowerCase()));
        customerSections = customerSections.filter((section) =>
          section.id === "home" || section.id === "ai" || section.id === "account" || section.id === "exit" || allowedSet.has(section.id)
            // FTP, backend'de "sites" bölüm iznine bağlıdır (FtpController [RequireSubUserSection("sites")]).
            || (section.id === "ftp" && allowedSet.has("sites")));
      }
    } else {
      // Top-level müşteri: aboneliği altındaki ek kullanıcıları yönetir (Plesk "Users" sekmesi) — Hesabım'dan önce.
      const accountIndex = customerSections.findIndex((section) => section.id === "account");
      customerSections.splice(accountIndex >= 0 ? accountIndex : customerSections.length - 1, 0, {
        id: "subusers",
        label: t("panel.navigation.subUsers"),
        description: t("panel.subUsers.subtitle"),
        glyph: "EK"
      });
    }

    if (!customerSections.some((section) => section.id === activeSection.value)) {
      activeSection.value = "home";
    }

    return customerSections;
  }

  if (!isAdmin.value) {
    // Operator vb.: panel ayarları kapalı; kendi hesabı (2FA) açık.
    return sections.filter((section) =>
      section.id === "home" ||
      section.id === "monitor" ||
      section.id === "ai" ||
      section.id === "account" ||
      section.id === "exit");
  }

  // Tam panel: domaine özel araçlar (SSL/DNS/PHP/Dosyalar) üst menüde DEĞİL, yalnızca
  // Web Siteleri > domain > araçlar altında. "Dosyalar" admin üst menüsünden çıkarılır
  // (hub'da "Dosyalar" aracı var). Müşteride üst menüde kalır (onların site hub'ı yok).
  const adminSections = sections.filter((section) => section.id !== "files");

  if (!adminSections.some((section) => section.id === activeSection.value)) {
    activeSection.value = "home";
  }

  return adminSections;
});

const activeSectionMeta = computed(() =>
  dashboardSections.value.find((section) => section.id === activeSection.value) ?? dashboardSections.value[0]);

onMounted(async () => {
  // Marka İLK İŞ olarak istenir ve beklenmez: giriş ekranı marka gelmeden de kullanılabilir
  // olmalı, ama marka geldiğinde (çoğu zaman form doldurulmadan önce) yerine oturur.
  void loadBranding();
  // Oturum düşerse (api/client.ts yanıt kapısı) kullanıcı ölü ekranda BEKLETİLMEZ.
  setSessionExpiredHandler(handleSessionExpired);
  await initializeView();
  await loadPanelUpdate();
});

onBeforeUnmount(() => {
  dashboardActive = false;
  resetDashboardCounts();
  installPollController?.abort();
  stopRefreshLoop();
  // Askı tazeleme zamanlayıcısının SAHİBİ bu görünüm: başlatan (loadDashboardData) da burası, o yüzden ayrılırken durdurur.
  subscriptionStore.stopAutoRefresh();
  setSessionExpiredHandler(null);
});

/*
 * Sunucu 401 dedi: oturum bitmiş. Panelde kalmak yanlış — kullanıcı her düğmede hata alır ve
 * sayfayı elle yenilemek zorunda kalırdı.
 *
 * `mode` KONTROLÜ ŞART: giriş ekranındayken de arka planda istek uçabilir (ör. marka/güncelleme
 * yoklaması). Zaten giriş ekranındaysak "oturumunuz sona erdi" demek kullanıcıyı boşuna korkutur
 * ve doldurmakta olduğu formun üstüne kırmızı şerit basardı.
 */
function handleSessionExpired() {
  if (mode.value !== "dashboard") {
    return;
  }

  stopRefreshLoop();
  navigationReady = false;
  mode.value = "auth";
  activeSection.value = "home";
  attentionOpen.value = false;
  attention.reset();
  requiresTwoFactor.value = false;
  // Askı bayrağı ve marka bir sonraki kullanıcıya sızmamalı (çıkış akışıyla aynı temizlik).
  subscriptionStore.reset();
  closeConfirmDialog();
  closePromptDialog();
  resetAllStores();
  void router.replace({ query: {} });
  panelPreferencesLoaded.value = false;
  brandingLoaded.value = false;
  Object.assign(panelPreferences, initialPanelPreferences);
  brandingForm.value = emptyBranding();
  applyBranding(emptyBranding());
  securityForm.allowedIpAddressesText = "";
  siteOpenRequest.value = null;
  mailDomainFromSearch.value = "";
  void loadBranding();
  showBanner(t("auth.unauthorized"), true);
}

async function initializeView() {
  bootstrapState.value = "loading";
  banner.value = "";
  try {
    const status = await setupStore.fetchStatus();
    setupForm.secureEntryPath = status.secureEntryPath ? status.secureEntryPath.replace("/", "") : "panel";
    setupForm.preferredLanguage = status.defaultLanguage.startsWith("en") ? "en" : "tr";
    await setPanelLocale(setupForm.preferredLanguage);
    setupForm.preferredHttpsPort = status.preferredHttpsPort;

    if (!status.isInitialized) {
      mode.value = "setup";
      return;
    }

    // Admin oluşturulmuş ama önerilen yazılım kurulumu HÂLÂ arka planda sürüyorsa, kullanıcıyı
    // login'e geçirme (kurulum bitmeden giriş yapmasın). Sayfa yenilense bile canlı ilerlemeyi
    // göster; kurulum bitince sayfayı yenileyip girişe düş.
    try {
      const progress = await setupStore.fetchProgress();
      if (progress.running && progress.title === "setup.installing_recommended") {
        mode.value = "setup";
        installing.value = true;
        installProgress.value = progress;
        void pollInstallProgress();
        return;
      }
    } catch {
      // İlerleme okunamadıysa normal akışa devam et.
    }

    mode.value = "auth";

    // Parola sıfırlama bağlantısıyla gelindiyse reset ekranını aç.
    const resetToken = new URLSearchParams(window.location.search).get("resetToken");
    if (resetToken) {
      resetForm.token = resetToken;
      // BELİRTEÇ ADRES ÇUBUĞUNDAN HEMEN SİLİNİR (eskiden yalnız BAŞARILI sıfırlamada siliniyordu).
      // Sıfırlama başarısız olduğunda -- ki en sık sebebi yeni parolanın kurala uymamasıdır --
      // "?resetToken=..." adres çubuğunda, tarayıcı geçmişinde ve o sayfadan yapılan her dış
      // isteğin Referer başlığında kalmaya devam ediyordu. Belirtecin kendisi bellekte
      // (resetForm.token) durduğu için tekrar deneme ÇALIŞMAYA DEVAM EDER; kaybedilen tek şey
      // adresin görünürlüğüdür.
      window.history.replaceState({}, "", window.location.pathname);
      authView.value = "reset";
      return;
    }

    await restoreSession();
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
    bootstrapState.value = "failed";
  } finally {
    if (bootstrapState.value === "loading") bootstrapState.value = "ready";
  }
}

async function submitForgotPassword() {
  try {
    await authStore.forgotPassword(forgotForm.email);
    forgotForm.email = "";
    authView.value = "login";
    // Numaralandırmayı engellemek için her zaman aynı bilgilendirme.
    showBanner(t("panel.auth.forgotSent"), false);
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

async function submitResetPassword() {
  if (resetForm.newPassword !== resetForm.confirmPassword) {
    showBanner(t("panel.auth.passwordMismatch"), true);
    return;
  }

  try {
    await authStore.resetPassword(resetForm.token, resetForm.newPassword);
    resetForm.token = "";
    resetForm.newPassword = "";
    resetForm.confirmPassword = "";
    authView.value = "login";
    // Adres zaten sayfa açılırken temizlendi (bkz. resetToken okuması); burada tekrar
    // temizlemek gereksiz ikinci bir kaynak olurdu.
    showBanner(t("panel.auth.resetSuccess"), false);
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

async function restoreSession() {
  const session = await authStore.fetchSession();

  if (!session.isAuthenticated) {
    stopRefreshLoop();
    mode.value = "auth";
    return;
  }

  restorePanelLocation();
  mode.value = "dashboard";
  await loadAuthenticatedDashboard();
}

async function loadAuthenticatedDashboard() {
  const actor = dashboardActorKey();
  const current = () => dashboardActive && mode.value === "dashboard" &&
    authStore.session?.isAuthenticated === true && dashboardActorKey() === actor;
  try {
    await loadDashboardData();
  } catch (error) {
    // Authentication succeeded. A partial count failure stays visible without
    // turning startup into a failure or disabling the dashboard's refresh loop.
    if (current()) showBanner(resolveApiMessage(error), true);
  }
  if (!current()) return false;
  restorePanelLocation();
  startRefreshLoop();
  return true;
}

/** Yalnız tek "/" ile başlayan göreli yola yönlendirir; "//evil" ve "\evil" reddedilir. */
function redirectToSecurePath(path: string) {
  const safe = safeRelativePath(path);
  if (!safe) {
    showBanner(t("panel.setup.unsafeRedirect"), true);
    return;
  }
  window.location.assign(safe);
}

async function submitSetup() {
  try {
    const result = await setupStore.initialize({ ...setupForm });
    setupSecurePath.value = result.secureEntryPath;

    // Önerilen yazılım yığını arka planda kuruluyorsa: ekranda donmuş gibi durmasın diye
    // adım adım canlı ilerlemeyi göster; bitince güvenli giriş yoluna geç.
    if (result.installationInProgress) {
      installing.value = true;
      await pollInstallProgress();
      return;
    }

    showBanner(`${t("panel.setup.success")} ${result.secureEntryPath}`, false);
    redirectToSecurePath(result.secureEntryPath);
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

/** Kurulumda ✕ ile biten adımlar. Boş dizi "hepsi geçti" demektir. */
const failedSteps = computed(() =>
  (installProgress.value?.steps ?? []).filter((step) => step.status === "failed"));

/**
 * Kurulum sonucu OKUNMADAN geçilemez mi.
 *
 * ÖLÇÜLDÜ — düzeltilen hata: işlem bittiğinde ekran, sonucu ne olursa olsun 1,2 saniye sonra
 * kendini panele yönlendiriyordu. Yani "Kurulumda bir sorun oluştu" başlığı ve altındaki gerçek
 * hata metni 1,2 saniye görünüp gidiyordu; kullanıcının ürünle ilk karşılaşmasında okuyamadığı
 * tek şey, tam da okuması gereken şeydi. Aynı şey kısmi başarısızlıkta daha da sinsiydi: işlem
 * "tamamlandı" sayıldığı için başlık bile sorun olduğunu söylemiyordu.
 *
 * Bir şey ters gittiyse yönlendirme KULLANICININ kararına bırakılır; her şey yolundaysa
 * davranış eskisi gibi otomatiktir.
 */
const installHalted = computed(() =>
  Boolean(installProgress.value) &&
  (installProgress.value!.failed || failedSteps.value.length > 0));

/**
 * Kurulum ekranından panele geçiş.
 *
 * Submit akışında güvenli giriş yolu elimizde (assign); sayfa yenilenip gelindiyse güvenli yol
 * gizli olduğundan sayfayı yeniden yükle (durum "kurulu" + ilerleme bittiği için login ekranı
 * açılır).
 */
function continueAfterInstall() {
  if (setupSecurePath.value) {
    redirectToSecurePath(setupSecurePath.value);
  } else {
    window.location.reload();
  }
}

const installConnectionFailures = ref(0);
const installLastChecked = ref("");
const installPolling = ref(false);
let installPollController: AbortController | null = null;
async function pollInstallProgress() {
  if (installPolling.value) return;
  const controller = new AbortController();
  installPollController = controller;
  installPolling.value = true;
  installConnectionFailures.value = 0;
  try {
    const result = await pollProgress({
      signal: controller.signal,
      fetch: () => setupStore.fetchProgress(controller.signal),
      receive: (progress) => { installProgress.value = progress; installLastChecked.value = new Date().toLocaleTimeString(getFormattingLocale()); },
      complete: (progress) => progress.completed || progress.failed,
      connection: (failures) => { installConnectionFailures.value = failures; }
    });
    if (result !== "complete" || installHalted.value) return;
    await abortableDelay(1200, controller.signal);
    if (!controller.signal.aborted) continueAfterInstall();
  } catch (error) {
    if (!controller.signal.aborted) showBanner(resolveApiMessage(error), true);
  } finally {
    installPolling.value = false;
    if (installPollController === controller) installPollController = null;
  }
}

function setupStepLabel(name: string): string {
  // İsim bir i18n anahtarıysa çevir; değilse (ürün adı: "MySQL 8" gibi) olduğu gibi göster.
  return i18n.te(name) ? t(name) : name;
}

async function submitLogin() {
  try {
    const result = await authStore.login({ ...loginForm, twoFactorCode: loginForm.twoFactorCode || undefined });
    if (result.requiresTwoFactor) {
      requiresTwoFactor.value = true;
      showBanner(t("panel.auth.twoFactorRequired"), false);
      return;
    }

    requiresTwoFactor.value = false;
    loginForm.password = "";
    loginForm.twoFactorCode = "";
    restorePanelLocation();
    mode.value = "dashboard";
    // Giriş yapan kişi bir bayinin müşterisiyse artık O BAYİNİN markasını görmeli; giriş
    // ekranındaki sunucu markası panelin içine taşınmamalı.
    void loadBranding();
    // "Giriş başarılı" yalnız ana sayfada bir kez görünüp ~4 sn sonra kaybolur.
    showBanner(t("panel.auth.loginSuccess"), false, 4000);
    if (!await loadAuthenticatedDashboard()) return;
    // Girişten hemen sonra da "yeni sürüm" bandı görünsün (mount'taki kontrol login öncesiydi).
    void loadPanelUpdate();
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

async function logout() {
  if (!await allowNavigation()) return;
  try {
    await authStore.logout();
    stopRefreshLoop();
    navigationReady = false;
    mode.value = "auth";
    activeSection.value = "home";
    await router.replace({ query: {} });
    attentionOpen.value = false;
    attention.reset();
    requiresTwoFactor.value = false;
    // Salt okunur bayrağı bir sonraki kullanıcıya sızmamalı.
    subscriptionStore.reset();
    // MARKA DA SIZMAMALI: çıkan kullanıcı bir bayinin müşterisiyse, o bayinin logosu/adı bir
    // sonraki kişinin giriş ekranında asılı kalırdı. Yeniden çözülünce sunucu markasına döner.
    brandingLoaded.value = false;
    panelPreferencesLoaded.value = false;
    Object.assign(panelPreferences, initialPanelPreferences);
    brandingForm.value = emptyBranding();
    applyBranding(emptyBranding());
    securityForm.allowedIpAddressesText = "";
    siteOpenRequest.value = null;
    mailDomainFromSearch.value = "";
    void loadBranding();
    showBanner(t("panel.auth.logoutSuccess"), false);
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

async function loadDashboardData() {
  resetDashboardCounts();
  const request = dashboardRead, actor = dashboardActorKey();
  const current = () => dashboardActive && dashboardRead === request && dashboardActorKey() === actor &&
    authStore.session?.isAuthenticated === true;
  if (!current()) return false;
  const admin = isAdmin.value, customer = isCustomer.value, reseller = isReseller.value;
  /*
   * ASKI DURUMU HER ŞEYDEN ÖNCE ölçülür: salt okunur kapısı (api/client.ts) bu çağrıda
   * kuruluyor. Yönetici askıya takılmadığı için sorulmaz, bayrak da temizlenir.
   */
  if (customer || reseller) {
    await subscriptionStore.fetchMine();
  } else {
    subscriptionStore.reset();
  }

  if (!current()) return false;
  // Zamanlayıcı YALNIZ oturum hâlâ geçerliyse başlar: çıkış sırasında biten bir yükleme onu yeniden başlatmasın.
  // Askı kalkınca/gelince ekran sayfa yenilenmeden yetişsin (60 sn + sekme odağı).
  if (customer || reseller) subscriptionStore.startAutoRefresh();

  // Each count is measured independently. A failed server overview must not turn
  // readable tenant data into zero, or prevent those scoped requests from running.
  const reads: Promise<unknown>[] = [systemStore.fetchOverview()];
  if (canReadDashboardSection("mail")) reads.push(getMailWorkspace().then(workspace => {
    // No selected domain: read the scoped domain inventory and its counts, without
    // downloading individual mailboxes, aliases or mailing lists.
    if (typeof workspace.installed !== "boolean" || typeof workspace.configured !== "boolean" ||
      !Array.isArray(workspace.domains) || (workspace.installed && !workspace.configured) ||
      workspace.domains.some(domain => domain.accountCountMeasured !== true ||
        !Number.isSafeInteger(domain.accountCount) || domain.accountCount < 0))
      throw new Error(t("panel.common.loadFailed"));
    if (current()) measuredMailCount.value = workspace.domains.reduce((sum, domain) => sum + domain.accountCount, 0);
  }));
  if (canReadDashboardSection("sites")) reads.push(sitesStore.fetchSites().then(() => {
    if (current()) measuredSites.value = sitesStore.loaded;
  }));
  if (canReadFtpCount.value) reads.push(getFtpUsers().then(users => {
    if (!Array.isArray(users) || users.some(user => !user || typeof user.userName !== "string" || !user.userName.trim()))
      throw new Error(t("panel.common.loadFailed"));
    if (current()) measuredFtpCount.value = users.length;
  }));
  if ((customer || reseller) && canReadDashboardSection("database")) reads.push(getMyDatabases().then(databases => {
    if (!Array.isArray(databases) || databases.some(database => !database || typeof database.engine !== "string" ||
      !database.engine.trim() || typeof database.name !== "string" || !database.name.trim()))
      throw new Error(t("panel.common.loadFailed"));
    if (current()) measuredDatabaseCount.value = databases.length;
  }));
  if (admin || reseller) reads.push(authStore.fetchUsers().then(users => {
    if (!Array.isArray(users) || users.some(user => !user || typeof user.id !== "string" || !user.id ||
      !["Administrator", "Reseller", "Customer", "Operator"].includes(user.role)) || new Set(users.map(user => user.id)).size !== users.length)
      throw new Error(t("panel.common.loadFailed"));
    // Additional subscription users and panel staff are not separate customers/resellers.
    if (current()) measuredAccountCount.value = users.filter(user => !user.parentUserId &&
      (user.role === "Customer" || (admin && user.role === "Reseller"))).length;
  }));
  if (admin) {
    reads.push(authStore.fetchAuditLogs(), phpStore.fetchVersions(),
      authStore.fetchSecuritySettings().then(settings => {
        if (!current()) return;
        securityForm.secureEntryPath = settings.secureEntryPath.replace("/", "");
        securityForm.allowedIpAddressesText = settings.allowedIpAddresses.join("\n");
      }),
      getPanelPreferences().then(async preferences => {
        if (!current() || preferencesBusy.value) return;
        Object.assign(panelPreferences, preferences);
        savedServerAddress.value = preferences.serverAddress;
        savedPanelPreferences = { ...preferences };
        panelPreferencesLoaded.value = true;
        await setPanelLocale(preferences.defaultLanguage);
        if (current()) applyAppearance(preferences);
      }),
      softwareStore.fetchCatalog(),
      databasesStore.fetchEngines().then(async statuses => {
        if (!current()) return;
        const engines = statuses.filter(status => status.installed);
        // An installed engine without working credentials is unknown, not empty.
        if (engines.some(engine => !engine.ready)) throw new Error(t("panel.common.loadFailed"));
        const workspaces = await Promise.all(engines.map(engine => databasesStore.fetchWorkspace(engine.engine)));
        if (workspaces.some(workspace => !Array.isArray(workspace.databases))) throw new Error(t("panel.common.loadFailed"));
        if (current()) measuredDatabaseCount.value = workspaces.reduce((sum, workspace) => sum + workspace.databases.length, 0);
      }));
  }
  const results = await Promise.allSettled(reads);
  if (!current()) return false;
  if (customer && measuredSites.value && activeSection.value === "home" && !router.currentRoute.value.query.section && sitesStore.sites.length > 0) {
    activeSection.value = "sites";
  }
  if (admin && sitesStore.selectedSiteName) {
    await Promise.allSettled([
      appsStore.fetchConfiguration(sitesStore.selectedSiteName),
      proxyStore.fetchConfiguration(sitesStore.selectedSiteName)
    ]);
  }

  if (!current()) return false;
  const failure = results.find((result): result is PromiseRejectedResult => result.status === "rejected");
  if (failure) throw failure.reason;
  return true;
}

const { busy: preferencesBusy, run: mutatePanelPreferences } = usePanelPreferencesMutation({
  actor: dashboardActorKey,
  allowed: () => dashboardActive && isAdmin.value && authStore.session?.isAuthenticated === true && panelPreferencesLoaded.value,
  before: () => { dashboardRead++; },
  apply: async (updated, current) => {
    Object.assign(panelPreferences, updated);
    savedServerAddress.value = updated.serverAddress;
    savedPanelPreferences = { ...updated };
    await setPanelLocale(updated.defaultLanguage);
    if (!current()) return;
    applyAppearance(updated);
    setupForm.preferredHttpsPort = updated.preferredHttpsPort;
    const sync = updated.serverAddressDnsSync;
    dnsSyncFeedbackVersion.value++;
    showBanner(t(dnsSyncHasFailure(sync) ? (sync?.pending ? "panel.settings.dnsSync.pending" : "panel.settings.dnsSync.partial") : "panel.settings.saved"), dnsSyncHasFailure(sync));
  },
  failure: error => showBanner(resolveApiMessage(error), true)
});

async function savePanelPreferences() {
  const { serverAddressDnsSync: _readOnlySync, ...payload } = panelPreferences;
  await mutatePanelPreferences(() => updatePanelPreferences({ ...payload }, true));
}

async function retryServerAddressDns(oldAddress: string) {
  if (oldAddress.trim()) await mutatePanelPreferences(() => syncServerAddressDns(oldAddress.trim()));
}
function applyAppearance(preferences: PanelPreferences) {
  const resolvedTheme = preferences.themeMode === "system"
    ? (window.matchMedia("(prefers-color-scheme: light)").matches ? "light" : "dark")
    : preferences.themeMode;
  document.documentElement.dataset.theme = resolvedTheme;
  document.documentElement.dataset.density = preferences.uiDensity;
  resolvedThemeMode.value = resolvedTheme;
  // Oturum öncesi (login ekranı) ve sonraki açılışlarda temayı korumak için.
  try {
    localStorage.setItem("adapanel-theme", resolvedTheme);
  } catch {
    // localStorage kapalıysa sessizce geç
  }
}

/*
 * ÖZEL MARKA — yükleme ve uygulama.
 *
 * Marka, oturum durumu HER DEĞİŞTİĞİNDE yeniden çözülür (açılış, giriş, çıkış): kimin markasını
 * göreceğimiz kim olduğumuza bağlı. Çıkışta yenilenmezse, çıkan bayi müşterisinin markası bir
 * sonraki kişinin GİRİŞ ekranında asılı kalırdı.
 */
const brandName = computed(() => branding.value.panelName || panelPreferences.panelName || "AdaPanel");
const brandLogo = computed(() => branding.value.logoDataUrl);

function applyBranding(brand: Branding, invalidate = true) {
  if (invalidate) brandingWorkspace.invalidate();
  branding.value = brand;

  const documentTitle = brand.panelName || panelPreferences.panelName || "AdaPanel";
  document.title = documentTitle;

  const iconLink = document.querySelector<HTMLLinkElement>('link[rel~="icon"]');
  if (iconLink) {
    iconLink.href = brand.faviconDataUrl || "/favicon.svg";
  }

  // Vurgu rengi bir CSS bildirimine yazılıyor: sunucu doğrulasa da burada BİR KEZ DAHA süzülür.
  // Değer stil sayfasındaki `:root[data-brand-accent]` kuralını açar (bkz. styles/base.css).
  const root = document.documentElement;
  if (/^#[0-9a-fA-F]{6}$/.test(brand.accentColor)) {
    root.style.setProperty("--brand-accent", brand.accentColor);
    root.dataset.brandAccent = "";
  } else {
    root.style.removeProperty("--brand-accent");
    delete root.dataset.brandAccent;
  }
}

function openBrandingTab() {
  settingsTab.value = "branding";
  void loadBrandingSettings();
}

function pickAccentColor(event: Event) {
  brandingForm.value.accentColor = (event.target as HTMLInputElement).value;
}

const resolvedThemeMode = ref(document.documentElement.dataset.theme === "light" ? "light" : "dark");

// Üst bardaki tema düğmesi: anında uygular, tercihi kalıcılaştırır.
async function toggleTheme() {
  const next = resolvedThemeMode.value === "light" ? "dark" : "light";
  panelPreferences.themeMode = next;
  applyAppearance(panelPreferences);
  if (isAdmin.value && savedPanelPreferences) {
    // A theme click must never publish an edited server IP or other unsaved settings.
    const { serverAddressDnsSync: _readOnlySync, ...saved } = savedPanelPreferences;
    await mutatePanelPreferences(() => updatePanelPreferences({ ...saved, themeMode: next }), async updated => {
      savedPanelPreferences = { ...updated };
    });
  }
}

async function refreshDashboard() {
  const actor = dashboardActorKey();
  try {
    if (await loadDashboardData()) showBanner(t("panel.dashboard.refreshed"), false);
  } catch (error) {
    if (dashboardActive && dashboardActorKey() === actor) showBanner(resolveApiMessage(error), true);
  }
}

/*
 * ÜST BARDAKİ ARAMADAN GELEN VARLIK SEÇİMİ.
 *
 * Arama artık site/alan adı da buluyor; sonuç tıklanınca kullanıcıyı "Web Siteleri" listesine
 * bırakmak yetmez — aradığı sitenin panosunda olmalı. `seq` sayacı ŞART: aynı siteyi arka arkaya
 * seçmek prop değerini değiştirmediği için izleyici tetiklenmez ve ikinci tıklama ölü kalırdı.
 */
const siteOpenRequest = ref<{ siteName: string; seq: number } | null>(null);
const mailDomainFromSearch = ref("");
let siteOpenSeq = 0;

async function openSiteFromSearch(siteName: string) {
  if (!await allowNavigation()) return;
  siteOpenRequest.value = null;
  await router.push({ query: { section: "sites", site: siteName, tab: "pano" } });
  window.scrollTo({ top: 0, behavior: "auto" });
}

async function openMailDomainFromSearch(domain: string) {
  if (!await allowNavigation()) return;
  // MailView seçili alan adını YALNIZ kurulum anında okur (`selectedDomain` ref'i props.domain
  // ile başlatılır). Bu yüzden `:key` ile yeniden kurulur: zaten Posta bölümündeyken başka bir
  // alan adı aramak aksi halde hiçbir şey yapmazdı.
  mailDomainFromSearch.value = domain;
  activeSection.value = "mail";
  window.scrollTo({ top: 0, behavior: "auto" });
}

async function handleNavigation(sectionId: string) {
  if (sectionId !== "attention" && !await allowNavigation()) return;
  // Menüden bilinçli bir seçim: "yetkisiz" açıklaması kapanır.
  if (sectionId !== "attention") deniedSection.value = "";
  if (sectionId === "exit") {
    void logout();
    return;
  }

  // Ana sayfadaki özet kartı → dikkat çekmecesini aç (ayrı bir ekrana gitmeden).
  if (sectionId === "attention") {
    openAttention();
    return;
  }

  // Ana sayfadaki "Yeni sürüm" bandı → Ayarlar > Güncellemeler sekmesi.
  if (sectionId === "updates") {
    activeSection.value = "settings";
    settingsTab.value = "updates";
    window.scrollTo({ top: 0, behavior: "auto" });
    return;
  }

  siteOpenRequest.value = null;
  // Dikkat maddelerinin mantıksal bölümleri ("dns" → Web Siteleri, "health" → Sunucu Araçları).
  activeSection.value = ATTENTION_SECTION_ALIASES[sectionId] ?? sectionId;
  // Bayide "Ayarlar"ın tek sekmesi MARKA'dır; varsayılan sekme ("general") yönetici içindir ve
  // bayide boş bir ekran gösterirdi.
  if (activeSection.value === "settings" && !isAdmin.value) {
    openBrandingTab();
  }
  // Menüden Posta'ya gitmek her zaman alan adı LİSTESİNDEN başlar: aramayla açılmış eski bir
  // alan adı burada seçili kalsaydı kullanıcı yanlış alan adında işlem yapabilirdi.
  if (activeSection.value === "mail") {
    mailDomainFromSearch.value = "";
  }
  window.scrollTo({ top: 0, behavior: "auto" });
}

// Dikkat çekmecesi: açılışta taze veri çeker (rozet 60 sn'de bir tazelenir, açılınca beklenmez).
function openAttention() {
  attentionOpen.value = true;
  void loadAttention(false);
}

function toggleAttention() {
  if (attentionOpen.value) {
    attentionOpen.value = false;
    return;
  }

  openAttention();
}

/**
 * Dikkat özetini çeker. `silent` (arka plan turu) hata gösterme; kullanıcı tetiklediyse
 * çekmecede hata satırı görünür. Uç admin-only olduğundan diğer roller için hiç çağrılmaz.
 */
async function loadAttention(silent = true) {
  if (!isAdmin.value || mode.value !== "dashboard") {
    return;
  }

  await attention.refresh(silent);
}

// Ana sayfa banner'ı için panel güncelleme durumunu bir kez çek (admin; GitHub Releases'e bakar, hata olursa sessiz).
async function loadPanelUpdate() {
  if (!isAdmin.value) {
    return;
  }

  try {
    panelUpdate.value = await checkForUpdate();
    panelUpdateLoad.clear();
  } catch (error) {
    panelUpdate.value = null;
    panelUpdateLoad.capture(error);
  }
}

const callerIpAddress = computed(() => authStore.securitySettings?.callerIpAddress ?? "");
const callerIpListed = computed(() => {
  const entries = securityForm.allowedIpAddressesText.split(/[\n,]/g).map((item) => item.trim()).filter(Boolean);
  return entries.length === 0 || entries.includes(callerIpAddress.value);
});

const hasLoopbackEntry = computed(() => securityForm.allowedIpAddressesText.split(/[\n,]/g)
  .map((item) => item.trim().toLowerCase())
  .some((item) => item === "127.0.0.1" || item === "::1" || item === "localhost"));

function addCallerIpToList() {
  if (!callerIpAddress.value || callerIpListed.value) return;
  const current = securityForm.allowedIpAddressesText.trim();
  securityForm.allowedIpAddressesText = current ? `${current}\n${callerIpAddress.value}` : callerIpAddress.value;
}

async function saveSecuritySettings() {
  try {
    const allowedIpAddresses = securityForm.allowedIpAddressesText.split(/[\n,]/g).map((item) => item.trim()).filter(Boolean);
    const previousPath = readSecureEntryPath();
    const updated = await authStore.updateSecuritySettings({
      secureEntryPath: securityForm.secureEntryPath,
      allowedIpAddresses,
      hasIpRestrictions: allowedIpAddresses.length > 0
    });

    showBanner(t("panel.security.saved"), false);
    const nextPath = updated.secureEntryPath.replace("/", "");
    if (nextPath && nextPath !== previousPath) {
      redirectToSecurePath(updated.secureEntryPath);
    }
  } catch (error) {
    showBanner(resolveApiMessage(error), true);
  }
}

function startRefreshLoop() {
  stopRefreshLoop();
  const overviewEpoch = getSessionEpoch();
  refreshHandle = window.setInterval(() => {
    if (mode.value === "dashboard" && overviewEpoch === getSessionEpoch() && !document.hidden && !systemStore.loading) {
      void systemStore.fetchOverview().catch(() => {});
    }
  }, 15000);

  // Dikkat toplayıcısı AĞIR (servis/DNS/güncelleme taraması) → 60 sn'de bir, sekme
  // arka plandayken hiç değil.
  attentionHandle = window.setInterval(() => {
    if (mode.value === "dashboard" && !document.hidden) {
      void loadAttention(true);
    }
  }, 60000);

  // Panele girer girmez rozet dolsun (kullanıcı hiçbir sekmeye gitmeden sorunu görsün).
  void loadAttention(true);
}

function stopRefreshLoop() {
  if (refreshHandle !== null) {
    window.clearInterval(refreshHandle);
    refreshHandle = null;
  }

  if (attentionHandle !== null) {
    window.clearInterval(attentionHandle);
    attentionHandle = null;
  }
}

let bannerDismissTimer: ReturnType<typeof setTimeout> | null = null;

function showBanner(message: string, isError: boolean, autoDismissMs = 0) {
  if (bannerDismissTimer) {
    clearTimeout(bannerDismissTimer);
    bannerDismissTimer = null;
  }

  banner.value = message;
  bannerError.value = isError;

  // Geçici bilgi mesajları (örn. "giriş başarılı") bir kez gösterilip kaybolur;
  // her sayfada asılı kalmaz.
  if (autoDismissMs > 0) {
    bannerDismissTimer = setTimeout(() => {
      banner.value = "";
      bannerDismissTimer = null;
    }, autoDismissMs);
  }
}

function resolveApiMessage(error: unknown): string {
  const key = extractApiMessage(error);
  const translated = t(key);
  const message = translated === key ? key : translated;
  const details = extractApiDetails(error);
  return details ? `${message}\n\n${details}` : message;
}
</script>

<style scoped>
.setup-progress {
  display: grid;
  gap: var(--sp-10);
}

.setup-progress h3 {
  margin: 0;
}

.progress-steps {
  list-style: none;
  margin: var(--sp-6) 0 0;
  padding: 0;
  display: grid;
  gap: var(--sp-8);
  max-height: 320px;
  overflow-y: auto;
}

/* Adım satırı: simge ÜSTE hizalı, çünkü satır artık iki satırlı olabiliyor (ad + sebep).
   Ortalanmış bir simge, iki satırlık bir hatada adın hizasını kaybediyordu. */
.progress-step {
  display: flex;
  align-items: flex-start;
  gap: var(--sp-10);
  padding: var(--sp-8) var(--sp-12);
  border: 1px solid var(--panel-border);
  border-radius: var(--radius-sm);
  background: var(--surface-2);
  font-size: var(--fs-md);
}

.progress-step.done {
  color: var(--accent-text);
}

.progress-step.failed {
  color: var(--danger-text);
  border-color: color-mix(in srgb, var(--danger-1) 40%, transparent);
  background: var(--danger-bg);
}

.step-text {
  display: grid;
  gap: var(--sp-2);
  min-width: 0;
}

/* Sunucudan gelen ham hata metni: uzun ve tek parça olabilir, satırı taşırıp kartı yatay
   kaydırmasın. */
.step-text small {
  color: var(--text-muted);
  font-size: var(--fs-2xs);
  line-height: 1.45;
  overflow-wrap: anywhere;
}

.step-icon {
  display: inline-grid;
  place-items: center;
  width: 18px;
  height: 18px;
  margin-top: 1px;
  flex: none;
  font-weight: 700;
}

.step-spinner {
  width: 13px;
  height: 13px;
  border: 2px solid color-mix(in srgb, var(--accent-1) 40%, transparent);
  border-top-color: var(--accent-1);
  border-radius: 50%;
  animation: setup-spin 0.7s linear infinite;
}

@keyframes setup-spin {
  to { transform: rotate(360deg); }
}

.setup-shell {
  display: grid;
  place-items: center;
  min-height: 100vh;
  padding: var(--sp-20);
}

.auth-card {
  width: min(720px, 100%);
  display: grid;
  gap: var(--sp-20);
  padding: var(--sp-28);
  border-radius: 28px;
  border: 1px solid var(--panel-border);
  background: linear-gradient(180deg, var(--surface-1), var(--surface-0));
  box-shadow: var(--panel-shadow);
}

.auth-copy {
  display: grid;
  gap: var(--sp-10);
}

.auth-copy h1 {
  margin: 0;
  font-size: clamp(1.65rem, 4vw, 2.2rem);
}

.lead {
  margin: 0;
  color: var(--text-muted);
  line-height: 1.7;
}

.status-line {
  width: 64px;
  height: 6px;
  border-radius: 999px;
  background: linear-gradient(135deg, var(--accent-1), color-mix(in srgb, var(--accent-1) 20%, transparent));
}

.form-grid,
.banner-stack {
  display: grid;
  gap: var(--sp-16);
}

/*
 * GİRİŞ KARTININ FORMLARI — SÜTUN SAYISI BURADA KARARLAŞTIRILIR.
 *
 * `.form-grid` panel genelinin form ızgarasıdır ve base.css'te ÜÇ sütundur (yalnız 900px altında
 * ikiye, 720px altında bire iner). Bu kart ise en fazla 720px genişliğinde ve masaüstünde ekran
 * 900px'in üstünde olduğu için üç sütun kuralı burada da geçerliydi: giriş formunun iki alanı ve
 * onay kutusu tek satıra bölünüyor, düğmeler de kendi hücrelerine dağılıyordu. Kartın genişliği
 * ile ekranın genişliği aynı şey değil; kırılım kartın kendi ölçüsüne göre verilir.
 *
 * Giriş/parola formları TEK sütun (2-4 öge), kurulum formu İKİ sütun (8 alan; tek sütunda kart
 * ekranı taşacak kadar uzuyordu, üç sütunda alan başına ~215px kalıyor ve "Güvenli giriş yolu"
 * gibi etiketler sarıyordu; iki sütunda alan başına ~330px).
 */
.auth-form {
  grid-template-columns: minmax(0, 1fr);
}

.setup-form {
  grid-template-columns: repeat(2, minmax(0, 1fr));
}

/* Grup başlığı, onay kutusu ve gönder düğmesi ızgarayı BÖLMEZ: üçü de tam satır. */
.form-group-label,
.setup-form .checkbox,
.form-submit {
  grid-column: 1 / -1;
}

/* Alan grubunun adı. Kendi başına bir başlık değil bir AYIRAÇ: üstündeki gruptan çizgiyle
   ayrılır, ilkinde çizgi olmaz. */
.form-group-label {
  margin: 0;
  color: var(--text-soft);
  font-size: var(--fs-2xs);
  font-weight: 800;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

/* İkinci ve sonraki gruplar bir çizgiyle ayrılır; ilkinde çizgi olmaz (kartın kendi başlığı
   zaten hemen üstünde). Kardeş birleştiricisi kullanılıyor, `:not()` DEĞİL: bu depoda çıplak
   `:not()` özgüllüğü yükseltip bileşenlerin kendi kurallarını eziyor (bkz. CssSpecificityGuardTests). */
.form-group-label ~ .form-group-label {
  padding-top: var(--sp-12);
  border-top: 1px solid var(--panel-border);
}

/* Askı şeridi: başlık + sebep iki satır. Renklendirmeyi `.notice.error` zaten veriyor. */
.suspended-banner {
  display: grid;
  gap: var(--sp-4);
}

.settings-workspace {
  align-content: start;
}

.settings-tabs {
  max-width: 100%;
}

.settings-tabs button {
  width: auto;
}

.settings-account {
  display: grid;
  gap: 1px;
  min-width: 180px;
  text-align: right;
}

.settings-account span {
  color: var(--text-muted);
  font-size: var(--fs-2xs);
}

.settings-check {
  align-self: end;
  min-height: 39px;
}

.row-actions button {
  width: auto;
}

/* Onay kutusu satirlari DISARIDA: bunlar iki satirlik bir izgara degil, yan yana duran
   kutu+etikettir. Kapsamli `label` kurali element duzeyinde oldugu icin global
   `.check-field` kuralini eziyor, onay kutusu hucreyi kaplayip etiketi alt satira dusuruyordu.
   `:where()` KULLANILIYOR, duz `:not()` DEGIL: `:not(.x)` argumaninin ozgullugunu kurala EKLER
   ((0,1,1) -> (0,2,1)) ve boylece bilesenlerin kendi `.checkbox-field[data-v]` (0,2,0) kurallarini
   ezer -- SiteAliases'in onay kutulari tam olarak boyle bozulmustu. `:where()` her zaman SIFIR
   ozgullukte oldugu icin dislama yapar ama kurali guclendirmez. */
label:not(:where(.check-field, .checkbox-field, .checkbox-row)) {
  display: grid;
  gap: var(--sp-8);
}

input,
select,
textarea,
button {
  width: 100%;
}

/*
 * ÜÇÜNCÜL EYLEM ("Şifremi unuttum", "Girişe dön").
 *
 * Sınıf şablonda kullanılıyordu ama tanımı YALNIZCA FilesView'in kapsamlı stilindeydi; kapsamlı
 * CSS bileşenler arası geçmez, dolayısıyla burada hiç uygulanmıyordu. Düğme `secondary` + yukarıdaki
 * `button { width: 100% }` kuralıyla, birincil "Giriş yap" düğmesiyle AYNI boyda tam genişlikte
 * ikinci bir düğme olarak çiziliyordu — panelin ilk ekranında iki eşit ağırlıkta çağrı.
 *
 * Yukarıdaki `button` kuralı (0,1,1) özgüllükte; bu kural (0,2,0) olduğu için genişliği geri alır.
 * Kutusu, gölgesi ve gradyanı kaldırılır: bu bir bağlantıdır, bir eylem düğmesi değil.
 */
.link-button {
  width: auto;
  justify-self: center;
  min-height: 0;
  padding: var(--sp-4) var(--sp-6);
  border: 0;
  background: transparent;
  box-shadow: none;
  color: var(--accent-text);
  font-weight: 600;
  text-decoration: underline;
  text-underline-offset: 3px;
}

.link-button:not(:disabled):hover {
  background: transparent;
  box-shadow: none;
  filter: none;
  transform: none;
  color: var(--accent-1);
}

/* --- ÖZEL MARKA (white-label) --- */

/* Giriş ekranının marka başlığı. Logo yoksa yalnız ad görünür; ikisi de yoksa blok hiç basılmaz. */
.auth-brand {
  display: flex;
  align-items: center;
  gap: var(--sp-12);
  flex-wrap: wrap;
}

/* Yüklenen görselin ölçüsü kartı BOZAMAZ: yükseklik sabit, genişlik oranla ve üst sınırlı. */
.auth-logo {
  height: 44px;
  width: auto;
  max-width: 220px;
  object-fit: contain;
}

/* 1.05rem ölçekte YOKTU. Taşıma kuralı base.css ile aynı: en yakın adım (--fs-lg = 1rem, fark
   0.7px — çıplak gözle görünmez); ağırlık 700 ve `--text-strong` vurguyu zaten taşıyor. */
.auth-brand-name {
  font-size: var(--fs-lg);
  font-weight: 700;
  color: var(--text-strong);
}

.accent-row {
  display: flex;
  align-items: center;
  gap: var(--sp-8);
}

.accent-swatch {
  width: 44px;
  min-width: 44px;
  height: 34px;
  padding: var(--sp-2);
  cursor: pointer;
}

.brand-assets {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(240px, 1fr));
  gap: var(--sp-12);
}

.brand-asset {
  display: grid;
  gap: var(--sp-8);
  align-content: start;
  padding: var(--sp-12);
  border: 1px solid var(--panel-border);
  border-radius: var(--radius-md);
  background: var(--surface-1);
}

/* Önizleme alanı SABİT yükseklikte: logo yüklendiğinde/kaldırıldığında form zıplamasın. */
.brand-asset-preview {
  display: grid;
  place-items: center;
  min-height: 72px;
  padding: var(--sp-8);
  border: 1px dashed var(--panel-border);
  border-radius: var(--radius-sm);
  background: var(--surface-2);
}

.brand-asset-preview img {
  max-height: 56px;
  max-width: 100%;
  object-fit: contain;
}

.brand-asset button {
  width: auto;
  justify-self: start;
}

@media (max-width: 980px) {
  .settings-account {
    display: none;
  }
}

@media (max-width: 760px) {
  /* Kurulum formu bu genişlikte tek sütuna iner: iki sütunda alan başına ~350px kalıyor ama
     kartın kendi dolgusuyla birlikte alanlar sıkışmaya başlıyor. */
  .setup-form {
    grid-template-columns: minmax(0, 1fr);
  }

  .settings-tabs {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    width: 100%;
    overflow: visible;
  }

  .settings-tabs button {
    width: 100%;
    white-space: normal;
  }
}
</style>
