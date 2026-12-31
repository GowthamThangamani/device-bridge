import org.gradle.api.GradleException

plugins {
    id("com.android.application")
}

val sideBySideDebugInstall =
    providers.gradleProperty("deviceBridgeSideBySideDebug").orNull == "true"

if (file("google-services.json").exists() && !sideBySideDebugInstall) {
    pluginManager.apply("com.google.gms.google-services")
}

val uploadKeystorePath = providers.environmentVariable("DEVICE_BRIDGE_UPLOAD_KEYSTORE_PATH").orNull
val uploadKeystorePassword = providers.environmentVariable("DEVICE_BRIDGE_UPLOAD_KEYSTORE_PASSWORD").orNull
val uploadKeyAlias = providers.environmentVariable("DEVICE_BRIDGE_UPLOAD_KEY_ALIAS").orNull
val uploadKeyPassword = providers.environmentVariable("DEVICE_BRIDGE_UPLOAD_KEY_PASSWORD").orNull
val appVersionCode = providers.environmentVariable("DEVICE_BRIDGE_VERSION_CODE").orNull?.let { value ->
    value.toIntOrNull()?.takeIf { it > 0 }
        ?: throw GradleException("DEVICE_BRIDGE_VERSION_CODE must be a positive integer.")
} ?: 1
val releaseSigningValues = listOf(
    uploadKeystorePath,
    uploadKeystorePassword,
    uploadKeyAlias,
    uploadKeyPassword
)
val releaseSigningConfigured = releaseSigningValues.all { !it.isNullOrBlank() }

if (releaseSigningValues.any { !it.isNullOrBlank() } && !releaseSigningConfigured) {
    throw GradleException("Set all DEVICE_BRIDGE_UPLOAD_KEY_* environment variables to sign release builds.")
}

android {
    namespace = "dev.agentbridge.android"
    compileSdk = 36

    defaultConfig {
        applicationId = "in.co.rithamic.devicebridge"
        minSdk = 26
        targetSdk = 36
        versionCode = appVersionCode
        versionName = "0.1.0"
    }

    signingConfigs {
        if (releaseSigningConfigured) {
            create("release") {
                storeFile = file(uploadKeystorePath!!)
                storePassword = uploadKeystorePassword
                keyAlias = uploadKeyAlias
                keyPassword = uploadKeyPassword
            }
        }
    }

    buildTypes {
        getByName("debug") {
            if (sideBySideDebugInstall) {
                applicationIdSuffix = ".debug"
            }
        }
        getByName("release") {
            ndk {
                debugSymbolLevel = "FULL"
            }
            if (releaseSigningConfigured) {
                signingConfig = signingConfigs.getByName("release")
            }
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

tasks.configureEach {
    if (name == "bundleRelease" || name == "assembleRelease") {
        doFirst {
            if (!releaseSigningConfigured) {
                throw GradleException("Release signing credentials are required for Android release builds.")
            }
            if (!file(uploadKeystorePath!!).isFile) {
                throw GradleException("The configured Android upload keystore file does not exist.")
            }
        }
    }
}

dependencies {
    implementation(platform("com.google.firebase:firebase-bom:35.3.0"))
    implementation("com.google.firebase:firebase-messaging")
    implementation("com.google.android.gms:play-services-code-scanner:16.1.0")
    testImplementation("junit:junit:4.13.2")
}
