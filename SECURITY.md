# Seguridad

## Reporte responsable

No publiques vulnerabilidades, credenciales ni datos de clientes en issues o pull requests. Envía un reporte privado al propietario del repositorio con:

- Descripción y alcance del problema.
- Pasos reproducibles o una prueba de concepto segura.
- Impacto esperado.
- Versión, commit o entorno afectado.
- Evidencia sin incluir secretos reales ni datos personales.

## Secretos

Nunca guardes en Git:

- Cadenas de conexión.
- Claves JWT, API keys, tokens o contraseñas.
- Credenciales de SMTP, Clerk, DGII o proveedores cloud.
- Dumps de bases de datos con datos reales.
- Archivos `.env` o configuraciones locales.

Usa User Secrets durante el desarrollo y variables protegidas o un gestor de secretos en despliegues. Si un secreto se publicó, considéralo comprometido, revócalo y genera uno nuevo; borrar el archivo no elimina sus copias del historial de Git.

## Alcance del repositorio público

El repositorio está publicado para revisión profesional. El código público puede clonarse y copiarse técnicamente. La protección contra reutilización depende de una licencia elegida por el propietario y de no publicar componentes, datos o secretos privados.
