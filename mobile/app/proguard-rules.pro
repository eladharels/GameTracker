# R8 rules for the release build (MOB-20). R8 runs in FULL mode (the AGP default since 8.0).
#
# Gson reads and writes fields BY NAME, through reflection, and this app's models carry no
# @SerializedName (test/mobile-api.js refuses it). An obfuscated field is therefore a field
# the server's JSON never fills: every value null, with the build green. So every class in
# models.kt is kept whole, and test/runtime.test.js holds this list equal to models.kt.
# android.yml additionally reads the BUILT dex and fails if a field name did not survive.
-keep class ink.etech.gametracker.LoginRequest { *; }
-keep class ink.etech.gametracker.LoginResponse { *; }
-keep class ink.etech.gametracker.CreateTokenRequest { *; }
-keep class ink.etech.gametracker.CreatedToken { *; }
-keep class ink.etech.gametracker.Game { *; }
-keep class ink.etech.gametracker.GameUpdateRequest { *; }
-keep class ink.etech.gametracker.BacklogReorderRequest { *; }
-keep class ink.etech.gametracker.GameUpsertResult { *; }

# Gson: generic types (List<Game>) are read from signatures.
-keepattributes Signature, InnerClasses, EnclosingMethod, *Annotation*
-keep class com.google.gson.reflect.TypeToken { *; }
-keep class * extends com.google.gson.reflect.TypeToken

# Retrofit builds the API from the interface's annotations and generic return types, at run
# time. Retrofit 3 bundles these same rules; they are kept here too so the release build never
# depends on which library's consumer rules happen to apply (full mode removes what nothing keeps).
# They were added when Retrofit 2.9.0's bundled rules predated full mode and suspend functions.
-keep interface ink.etech.gametracker.GameTrackerApi { *; }
-keepattributes RuntimeVisibleAnnotations, RuntimeVisibleParameterAnnotations, AnnotationDefault
-keep,allowobfuscation,allowshrinking interface retrofit2.Call
-keep,allowobfuscation,allowshrinking class retrofit2.Response
-keep,allowobfuscation,allowshrinking class kotlin.coroutines.Continuation
-dontwarn org.codehaus.mojo.animal_sniffer.IgnoreJRERequirement
-dontwarn javax.annotation.**
-dontwarn kotlin.Unit
-dontwarn retrofit2.KotlinExtensions
-dontwarn retrofit2.KotlinExtensions$*

# Crash reports keep line numbers; the source file name is hidden.
-keepattributes SourceFile, LineNumberTable
-renamesourcefileattribute SourceFile

# MOB-43: the app's own class and member NAMES stay readable, so a crash report (CrashReport)
# names the code that failed. Shrinking still applies. The source is public, so obfuscating
# these names hid nothing; it only made every report unreadable without a mapping file that
# CI does not keep.
-keepnames class ink.etech.gametracker.** { *; }
# ...and the one library type whose message a crash report keeps (CrashFormat.MESSAGE_SAFE),
# so the report names it readably.
-keepnames class kotlin.UninitializedPropertyAccessException
