// Example Jenkins release job steps for a trusted Windows release job.
// Replace Demo.sln, the server URL, the assignment ID and the credential ID.
//
// Safety notes:
// - Use this only on isolated, trusted release agents. Never bind a production
//   signing key in pull-request builds.
// - Use a dedicated API client with the least required scopes (submit, status,
//   download) and a Jenkins Secret file credential for the API key.
// - Do not archive the credential file. The CLI validates and reads it; the key
//   is never placed in arguments, withEnv, the tool manifest, or logs.
// - Do not wrap the signing step in an unconditional retry loop. An ambiguous
//   POST is retried only by the client when the server advertises idempotency
//   support and with the same key.

pipeline {
    agent { label 'windows-release' }

    stages {
        stage('Prepare') {
            steps {
                // Local tool manifest from the consuming repository. Run
                // "dotnet tool restore" once after checkout/install.
                bat 'dotnet tool restore'
                bat 'dotnet restore Demo.sln'
            }
        }

        stage('Build and sign') {
            steps {
                withEnv([
                    'SEALFORGE_URL=https://sealforge.example.com',
                    // Non-zero assignment UUID from the dedicated CI client's
                    // signing permissions.
                    'SEALFORGE_ASSIGNMENT_ID=00000000-0000-0000-0000-000000000001'
                ]) {
                    // Jenkins Credentials Binding "Secret file" credential,
                    // exposed to the build only as the path variable.
                    withCredentials([file(credentialsId: 'sealforge-release-key',
                                          variable: 'SEALFORGE_API_KEY_FILE')]) {
                        powershell '''
                            $ErrorActionPreference = 'Stop'
                            foreach ($name in @('SEALFORGE_URL', 'SEALFORGE_ASSIGNMENT_ID', 'SEALFORGE_API_KEY_FILE')) {
                                if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name))) {
                                    throw "Gerekli Jenkins ayarı eksik: $name"
                                }
                            }
                            $path = $env:SEALFORGE_API_KEY_FILE
                            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw 'Credential dosyası yok.' }
                            if ((Get-Item -LiteralPath $path).Length -eq 0) { throw 'Credential dosyası boş.' }
                        '''
                        // Single build invocation. Failure stops the build and
                        // does not run later packaging or publishing steps.
                        // If the project needs a directory listing for its
                        // packaging step, open it inside this credential block
                        // with "dir" so it can read the signed output.
                        bat 'dotnet build Demo.sln -c Release --no-restore -p:SealForgeEnabled=true'
                    }
                }
            }
        }
    }
}
