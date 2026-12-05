# TabExtend ProGuard / R8 rules
-keep class com.tabextend.client.protocol.** { *; }
-keep class com.tabextend.client.video.** { *; }
-dontwarn org.bouncycastle.**
-dontwarn com.google.errorprone.annotations.**
-dontwarn javax.annotation.**
