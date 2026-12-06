import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("com.google.devtools.ksp")
}

// The TV's address and MAC come from a git-ignored tv.properties next to settings.gradle.kts (home network details
// stay out of the repo); the app also lets you edit them.
val tv = Properties().apply {
    val file = rootProject.file("tv.properties")
    if (file.exists()) file.inputStream().use { load(it) }
}

android {
    namespace = "org.dudi.direct.check"
    compileSdk = 37
    defaultConfig {
        applicationId = "org.dudi.direct.check"
        minSdk = 31
        targetSdk = 36
        versionCode = 1
        versionName = "0.1"
        buildConfigField("String", "TV_HOST", "\"${tv.getProperty("tvHost", "")}\"")
        buildConfigField("String", "TV_MAC", "\"${tv.getProperty("tvMac", "")}\"")
        buildConfigField("String", "TV_APP_ID", "\"${tv.getProperty("tvAppId", "")}\"")
    }
    buildFeatures { buildConfig = true }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin { jvmToolchain(17) }

dependencies {
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.10.2")
    implementation("com.google.mlkit:genai-prompt:1.0.0-beta5")
    implementation("com.google.mlkit:genai-schema:1.0.0-alpha2")
    implementation("androidx.appfunctions:appfunctions:1.0.0")
    ksp("androidx.appfunctions:appfunctions-compiler:1.0.0")
}
