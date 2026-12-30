# Keep JNI native methods
-keepclasseswithmembernames class * {
    native <methods>;
}
-keep class com.local.voicetranscription.asr.TinyAsrNative { *; }
