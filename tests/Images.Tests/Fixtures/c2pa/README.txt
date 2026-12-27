C.jpg is the sample image from the c2patool 0.27.23 release zip
(https://github.com/contentauth/c2pa-rs/releases/tag/c2patool-v0.27.23), signed with the
c2pa-rs test certificate, which is on no trust list. c2pa-rs is licensed MIT or Apache-2.0.

C_with_CAWG_data.c2patool-0.29.1.json is what c2patool 0.29.1 prints for the c2pa-rs test fixture
C_with_CAWG_data.jpg, run with Images' no-network settings file and the shipped
C2PA trust list. The image itself isn't kept here: its signer and its CAWG X.509 identity are both
untrusted test certificates, and c2patool still reports the manifest Valid.

signed-test.jxl.c2patool-0.29.1.json and signed-test.dng.c2patool-0.29.1.json are what c2patool
0.29.1 prints for a 100 x 100 JPEG XL (cjxl --container=1) and for IMG_1361.dng from the codec
corpus, each signed with c2patool's own sample ES256 key and an actions assertion that carries two
IPTC digital source types, then read with Images' no-network settings file and the shipped C2PA
trust list. The signed files aren't kept here.
